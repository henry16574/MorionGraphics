using System.Buffers.Binary;
using System.Text;

namespace Morion.Graphics.ColorManagement;

/// <summary>高精度 128-bit 浮點 RGBA 色彩（支援 HDR > 1.0 與廣色域線性計算，對應 <c>SKColorF</c>）。</summary>
public readonly record struct ColorF(float R, float G, float B, float A = 1f)
{
    public static ColorF Transparent => new(0f, 0f, 0f, 0f);
    public static ColorF Black => new(0f, 0f, 0f, 1f);
    public static ColorF White => new(1f, 1f, 1f, 1f);

    public static ColorF FromColor(Color c) =>
        new(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);

    public Color ToColor() => new(
        (byte)Math.Clamp(MathF.Round(R * 255f), 0f, 255f),
        (byte)Math.Clamp(MathF.Round(G * 255f), 0f, 255f),
        (byte)Math.Clamp(MathF.Round(B * 255f), 0f, 255f),
        (byte)Math.Clamp(MathF.Round(A * 255f), 0f, 255f));

    public ColorF Clamp01() => new(
        Math.Clamp(R, 0f, 1f),
        Math.Clamp(G, 0f, 1f),
        Math.Clamp(B, 0f, 1f),
        Math.Clamp(A, 0f, 1f));

    public ColorF Premultiply() => new(R * A, G * A, B * A, A);

    public ColorF Unpremultiply()
    {
        if (A <= 1e-6f) return Transparent;
        float inv = 1f / A;
        return new(R * inv, G * inv, B * inv, A);
    }

    public static ColorF Lerp(ColorF a, ColorF b, float t)
    {
        float k = Math.Clamp(t, 0f, 1f);
        return new(
            a.R + ((b.R - a.R) * k),
            a.G + ((b.G - a.G) * k),
            a.B + ((b.B - a.B) * k),
            a.A + ((b.A - a.A) * k));
    }
}

public enum ColorSpaceKind : byte
{
    Srgb = 0,
    LinearSrgb = 1,
    DisplayP3 = 2,
    Rec2020 = 3,
    CustomIcc = 4,
    AdobeRgb = 5,
    ProPhotoRgb = 6
}

public readonly record struct ColorMatrix3x3(
    float M00, float M01, float M02,
    float M10, float M11, float M12,
    float M20, float M21, float M22)
{
    public static ColorMatrix3x3 Identity => new(
        1f, 0f, 0f,
        0f, 1f, 0f,
        0f, 0f, 1f);

    public (float X, float Y, float Z) Transform(float r, float g, float b) => (
        (M00 * r) + (M01 * g) + (M02 * b),
        (M10 * r) + (M11 * g) + (M12 * b),
        (M20 * r) + (M21 * g) + (M22 * b));

    public static ColorMatrix3x3 Multiply(in ColorMatrix3x3 a, in ColorMatrix3x3 b) => new(
        (a.M00 * b.M00) + (a.M01 * b.M10) + (a.M02 * b.M20),
        (a.M00 * b.M01) + (a.M01 * b.M11) + (a.M02 * b.M21),
        (a.M00 * b.M02) + (a.M01 * b.M12) + (a.M02 * b.M22),

        (a.M10 * b.M00) + (a.M11 * b.M10) + (a.M12 * b.M20),
        (a.M10 * b.M01) + (a.M11 * b.M11) + (a.M12 * b.M21),
        (a.M10 * b.M02) + (a.M11 * b.M12) + (a.M12 * b.M22),

        (a.M20 * b.M00) + (a.M21 * b.M10) + (a.M22 * b.M20),
        (a.M20 * b.M01) + (a.M21 * b.M11) + (a.M22 * b.M21),
        (a.M20 * b.M02) + (a.M21 * b.M12) + (a.M22 * b.M22));

    public bool TryInvert(out ColorMatrix3x3 inv)
    {
        float c00 = (M11 * M22) - (M12 * M21);
        float c01 = -((M10 * M22) - (M12 * M20));
        float c02 = (M10 * M21) - (M11 * M20);
        float det = (M00 * c00) + (M01 * c01) + (M02 * c02);
        if (MathF.Abs(det) < 1e-10f)
        {
            inv = default;
            return false;
        }
        float s = 1f / det;
        inv = new ColorMatrix3x3(
            c00 * s, -((M01 * M22) - (M02 * M21)) * s, ((M01 * M12) - (M02 * M11)) * s,
            c01 * s, ((M00 * M22) - (M02 * M20)) * s, -((M00 * M12) - (M02 * M10)) * s,
            c02 * s, -((M00 * M21) - (M01 * M20)) * s, ((M00 * M11) - (M01 * M10)) * s);
        return true;
    }
}

/// <summary>純託管色彩空間定義與 XYZ D50/D65 轉換（支援 sRGB / Linear sRGB / Display P3 / Rec.2020 / ICC Profile）。</summary>
public sealed class ColorSpace
{
    private static readonly ColorMatrix3x3 SrgbToXyzD65 = new(
        0.4124564f, 0.3575761f, 0.1804375f,
        0.2126729f, 0.7151522f, 0.0721750f,
        0.0193339f, 0.1191920f, 0.9503041f);

    private static readonly ColorMatrix3x3 XyzD65ToSrgb = new(
         3.2404542f, -1.5371385f, -0.4985314f,
        -0.9692660f,  1.8760108f,  0.0415560f,
         0.0556434f, -0.2040259f,  1.0572252f);

    private static readonly ColorMatrix3x3 DisplayP3ToXyzD65 = new(
        0.4865709f, 0.2656677f, 0.1982173f,
        0.2289746f, 0.6917385f, 0.0792869f,
        0.0000000f, 0.0451134f, 1.0439444f);

    private static readonly ColorMatrix3x3 XyzD65ToDisplayP3 = new(
         2.4934969f, -0.9313836f, -0.4027108f,
        -0.8294890f,  1.7626641f,  0.0236247f,
         0.0358458f, -0.0761724f,  0.9568845f);

    private static readonly ColorMatrix3x3 Rec2020ToXyzD65 = new(
        0.6369580f, 0.1446169f, 0.1688810f,
        0.2627002f, 0.6779981f, 0.0593017f,
        0.0000000f, 0.0280727f, 1.0609851f);

    private static readonly ColorMatrix3x3 XyzD65ToRec2020 = new(
         1.7166512f, -0.3556708f, -0.2533663f,
        -0.6666844f,  1.6164812f,  0.0157685f,
         0.0176399f, -0.0427706f,  0.9421031f);

    private static readonly ColorMatrix3x3 AdobeRgbToXyzD65 = new(
        0.5767309f, 0.1855540f, 0.1881852f,
        0.2973769f, 0.6273491f, 0.0752741f,
        0.0270343f, 0.0706872f, 0.9911085f);

    private static readonly ColorMatrix3x3 XyzD65ToAdobeRgb = new(
         2.0413690f, -0.5649464f, -0.3446944f,
        -0.9692660f,  1.8760108f,  0.0415560f,
         0.0134474f, -0.1183897f,  1.0154096f);

    // Bradford-adapted ProPhoto RGB (ROMM) <-> XYZ (D65)
    private static readonly ColorMatrix3x3 ProPhotoRgbToXyzD65 = new(
        0.7977605f, 0.1351858f, 0.0313493f,
        0.2880711f, 0.7118432f, 0.0000857f,
        0.0000000f, 0.0000000f, 0.8251046f);

    private static readonly ColorMatrix3x3 XyzD65ToProPhotoRgb = new(
         1.3457990f, -0.2556075f, -0.0511063f,
        -0.5446225f,  1.5082327f,  0.0205360f,
         0.0000000f,  0.0000000f,  1.2119675f);

    // Bradford D50 -> D65 色適應矩陣，用於解析 ICC v2/v4 D50 PCS XYZ 表
    private static readonly ColorMatrix3x3 BradfordD50ToD65 = new(
         0.9555766f, -0.0230393f,  0.0631636f,
        -0.0282895f,  1.0099416f,  0.0210077f,
         0.0122982f, -0.0204830f,  1.3299098f);

    public static ColorSpace Srgb { get; } = new("sRGB", ColorSpaceKind.Srgb, true, 2.2f, SrgbToXyzD65, XyzD65ToSrgb, null);
    public static ColorSpace LinearSrgb { get; } = new("Linear sRGB", ColorSpaceKind.LinearSrgb, false, 1.0f, SrgbToXyzD65, XyzD65ToSrgb, null);
    public static ColorSpace DisplayP3 { get; } = new("Display P3", ColorSpaceKind.DisplayP3, true, 2.2f, DisplayP3ToXyzD65, XyzD65ToDisplayP3, null);
    public static ColorSpace Rec2020 { get; } = new("Rec.2020", ColorSpaceKind.Rec2020, false, 2.4f, Rec2020ToXyzD65, XyzD65ToRec2020, null);
    public static ColorSpace AdobeRgb { get; } = new("Adobe RGB (1998)", ColorSpaceKind.AdobeRgb, false, 563f / 256f, AdobeRgbToXyzD65, XyzD65ToAdobeRgb, null);
    public static ColorSpace ProPhotoRgb { get; } = new("ProPhoto RGB", ColorSpaceKind.ProPhotoRgb, false, 1.8f, ProPhotoRgbToXyzD65, XyzD65ToProPhotoRgb, null);

    private readonly bool _useSrgbTransfer;
    private readonly float _gamma;
    private readonly float[]? _trcLut;
    private readonly float[]? _invTrcLut;
    private readonly IccParametricCurve? _paraCurve;
    private readonly byte[]? _iccProfileBytes;

    private readonly record struct IccParametricCurve(ushort FuncType, float G, float A, float B, float C, float D, float E, float F);

    private ColorSpace(
        string name,
        ColorSpaceKind kind,
        bool useSrgbTransfer,
        float gamma,
        ColorMatrix3x3 toXyzD65,
        ColorMatrix3x3 fromXyzD65,
        byte[]? iccProfileBytes,
        float[]? trcLut = null,
        float[]? invTrcLut = null,
        IccParametricCurve? paraCurve = null)
    {
        Name = name;
        Kind = kind;
        _useSrgbTransfer = useSrgbTransfer;
        _gamma = gamma;
        ToXyzD65 = toXyzD65;
        FromXyzD65 = fromXyzD65;
        _iccProfileBytes = iccProfileBytes;
        _trcLut = trcLut;
        _invTrcLut = invTrcLut;
        _paraCurve = paraCurve;
    }

    public string Name { get; }
    public ColorSpaceKind Kind { get; }
    public bool IsLinear => !_useSrgbTransfer && Kind is not (ColorSpaceKind.Rec2020 or ColorSpaceKind.ProPhotoRgb) && _trcLut is null && _paraCurve is null && MathF.Abs(_gamma - 1f) < 1e-4f;
    public ColorMatrix3x3 ToXyzD65 { get; }
    public ColorMatrix3x3 FromXyzD65 { get; }
    public ReadOnlySpan<byte> IccProfileBytes => _iccProfileBytes;

    public float ToLinearComponent(float v)
    {
        if (IsLinear) return v;
        if (Kind == ColorSpaceKind.Rec2020) return Rec2020ToLinear(v);
        if (Kind == ColorSpaceKind.ProPhotoRgb) return ProPhotoToLinear(v);
        if (_trcLut is not null) return SampleLut(_trcLut, Math.Clamp(v, 0f, 1f));
        if (_paraCurve is { } pc) return EvalIccParametricToLinear(in pc, v);
        if (_useSrgbTransfer) return SrgbToLinear(v);
        return v <= 0f ? 0f : MathF.Pow(v, _gamma);
    }

    public float FromLinearComponent(float v)
    {
        if (IsLinear) return v;
        if (Kind == ColorSpaceKind.Rec2020) return LinearToRec2020(v);
        if (Kind == ColorSpaceKind.ProPhotoRgb) return LinearToProPhoto(v);
        if (_invTrcLut is not null) return SampleLut(_invTrcLut, Math.Clamp(v, 0f, 1f));
        if (_paraCurve is { } pc) return EvalIccParametricFromLinear(in pc, v);
        if (_useSrgbTransfer) return LinearToSrgb(v);
        return v <= 0f ? 0f : MathF.Pow(v, 1f / _gamma);
    }

    /// <summary>ProPhoto RGB (ROMM) 電光轉換函數 (EOTF)。</summary>
    public static float ProPhotoToLinear(float c)
    {
        if (c <= 0f) return 0f;
        return c < 0.03125f ? c / 16f : MathF.Pow(c, 1.8f);
    }

    /// <summary>ProPhoto RGB (ROMM) 光電轉換函數 (OETF)。</summary>
    public static float LinearToProPhoto(float c)
    {
        if (c <= 0f) return 0f;
        return c < 0.001953125f ? c * 16f : MathF.Pow(c, 1f / 1.8f);
    }

    private const float Rec2020Alpha = 1.09929682680944f;
    private const float Rec2020Beta = 0.018053968510807f;

    /// <summary>BT.2020 電光轉換函數 (EOTF)。</summary>
    public static float Rec2020ToLinear(float c)
    {
        if (c < 4.5f * Rec2020Beta) return c / 4.5f;
        return MathF.Pow((c + (Rec2020Alpha - 1f)) / Rec2020Alpha, 1f / 0.45f);
    }

    /// <summary>BT.2020 光電轉換函數 (OETF)。</summary>
    public static float LinearToRec2020(float c)
    {
        if (c < Rec2020Beta) return 4.5f * c;
        return (Rec2020Alpha * MathF.Pow(c, 0.45f)) - (Rec2020Alpha - 1f);
    }

    public ColorF Convert(ColorF src, ColorSpace target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (ReferenceEquals(this, target)) return src;

        float lr = ToLinearComponent(src.R);
        float lg = ToLinearComponent(src.G);
        float lb = ToLinearComponent(src.B);

        if (Kind != target.Kind || Kind == ColorSpaceKind.CustomIcc || target.Kind == ColorSpaceKind.CustomIcc)
        {
            if (!(Kind is ColorSpaceKind.Srgb or ColorSpaceKind.LinearSrgb &&
                  target.Kind is ColorSpaceKind.Srgb or ColorSpaceKind.LinearSrgb))
            {
                (float x, float y, float z) = ToXyzD65.Transform(lr, lg, lb);
                (lr, lg, lb) = target.FromXyzD65.Transform(x, y, z);
            }
        }

        return new ColorF(
            target.FromLinearComponent(lr),
            target.FromLinearComponent(lg),
            target.FromLinearComponent(lb),
            src.A);
    }

    public static float SrgbToLinear(float c)
    {
        if (c <= 0.04045f) return c / 12.92f;
        return MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    public static float LinearToSrgb(float c)
    {
        if (c <= 0.0031308f) return c * 12.92f;
        return (1.055f * MathF.Pow(c, 1f / 2.4f)) - 0.055f;
    }

    /// <summary>從 ICC Profile 位元組解析基礎三原色矩陣（<c>rXYZ</c>/<c>gXYZ</c>/<c>bXYZ</c>）、TRC 曲線（<c>curv</c> / <c>para</c>）與描述名稱並建立色彩空間。</summary>
    public static bool TryFromIccProfile(ReadOnlySpan<byte> iccBytes, out ColorSpace? colorSpace)
    {
        colorSpace = null;
        if (iccBytes.Length < 132) return false;
        if (!iccBytes.Slice(36, 4).SequenceEqual("acsp"u8)) return false;
        if (!iccBytes.Slice(16, 4).SequenceEqual("RGB "u8)) return false;

        int tagCount = BinaryPrimitives.ReadInt32BigEndian(iccBytes.Slice(128, 4));
        if (tagCount <= 0 || tagCount > 256 || 132 + (tagCount * 12) > iccBytes.Length) return false;

        (float X, float Y, float Z)? rXyz = null, gXyz = null, bXyz = null;
        float gamma = 2.2f;
        bool useSrgb = true;
        float[]? trcLut = null;
        float[]? invTrcLut = null;
        IccParametricCurve? paraCurve = null;
        string? descName = null;

        for (int i = 0; i < tagCount; i++)
        {
            int entry = 132 + (i * 12);
            ReadOnlySpan<byte> sig = iccBytes.Slice(entry, 4);
            uint off = BinaryPrimitives.ReadUInt32BigEndian(iccBytes.Slice(entry + 4, 4));
            uint len = BinaryPrimitives.ReadUInt32BigEndian(iccBytes.Slice(entry + 8, 4));
            if ((ulong)off + len > (ulong)iccBytes.Length || len > int.MaxValue) continue;

            ReadOnlySpan<byte> tagData = iccBytes.Slice((int)off, (int)len);
            if (sig.SequenceEqual("rXYZ"u8) && TryReadIccXyz(tagData, out var r)) rXyz = r;
            else if (sig.SequenceEqual("gXYZ"u8) && TryReadIccXyz(tagData, out var g)) gXyz = g;
            else if (sig.SequenceEqual("bXYZ"u8) && TryReadIccXyz(tagData, out var b)) bXyz = b;
            else if (sig.SequenceEqual("desc"u8) && TryReadIccDescription(tagData, out string? parsedDesc)) descName = parsedDesc;
            else if (sig.SequenceEqual("rTRC"u8))
            {
                if (TryReadIccParametric(tagData, out IccParametricCurve pc))
                {
                    paraCurve = pc;
                    gamma = pc.G;
                    useSrgb = false;
                    trcLut = null;
                    invTrcLut = null;
                }
                else if (TryReadIccCurvLut(tagData, out float[]? lut, out float[]? invLut))
                {
                    trcLut = lut;
                    invTrcLut = invLut;
                    paraCurve = null;
                    useSrgb = false;
                }
                else if (TryReadIccSimpleGamma(tagData, out float gVal))
                {
                    gamma = gVal;
                    useSrgb = false;
                    trcLut = null;
                    invTrcLut = null;
                    paraCurve = null;
                }
            }
        }

        if (!rXyz.HasValue || !gXyz.HasValue || !bXyz.HasValue) return false;

        var d50 = new ColorMatrix3x3(
            rXyz.Value.X, gXyz.Value.X, bXyz.Value.X,
            rXyz.Value.Y, gXyz.Value.Y, bXyz.Value.Y,
            rXyz.Value.Z, gXyz.Value.Z, bXyz.Value.Z);
        ColorMatrix3x3 d65 = ColorMatrix3x3.Multiply(BradfordD50ToD65, d50);

        if (!d65.TryInvert(out ColorMatrix3x3 inv)) return false;

        string finalName = string.IsNullOrWhiteSpace(descName) ? "ICC Profile" : $"ICC ({descName})";
        colorSpace = new ColorSpace(
            finalName,
            ColorSpaceKind.CustomIcc,
            useSrgb,
            gamma,
            d65,
            inv,
            iccBytes.ToArray(),
            trcLut,
            invTrcLut,
            paraCurve);
        return true;
    }

    private static bool TryReadIccXyz(ReadOnlySpan<byte> data, out (float X, float Y, float Z) xyz)
    {
        xyz = default;
        if (data.Length < 20 || !data[..4].SequenceEqual("XYZ "u8)) return false;
        const float invS15Fixed16 = 1f / 65536f;
        float x = BinaryPrimitives.ReadInt32BigEndian(data.Slice(8, 4)) * invS15Fixed16;
        float y = BinaryPrimitives.ReadInt32BigEndian(data.Slice(12, 4)) * invS15Fixed16;
        float z = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4)) * invS15Fixed16;
        xyz = (x, y, z);
        return true;
    }

    private static bool TryReadIccSimpleGamma(ReadOnlySpan<byte> data, out float gamma)
    {
        gamma = 2.2f;
        if (data.Length < 12 || !data[..4].SequenceEqual("curv"u8)) return false;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
        if (count == 0)
        {
            gamma = 1.0f;
            return true;
        }
        if (count == 1 && data.Length >= 14)
        {
            ushort u8Fixed8 = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(12, 2));
            gamma = Math.Clamp(u8Fixed8 / 256f, 0.5f, 4.0f);
            return true;
        }
        return false;
    }

    private static bool TryReadIccCurvLut(ReadOnlySpan<byte> data, out float[]? fwd, out float[]? inv)
    {
        fwd = null;
        inv = null;
        if (data.Length < 16 || !data[..4].SequenceEqual("curv"u8)) return false;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
        if (count < 2 || count > 65536 || 12L + (count * 2L) > data.Length) return false;

        int n = (int)count;
        fwd = new float[n];
        for (int i = 0; i < n; i++)
        {
            fwd[i] = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(12 + (i * 2), 2)) / 65535f;
        }

        // 建立固定大小反查表（假設 TRC 為單調非遞減曲線）
        const int invN = 1024;
        inv = new float[invN];
        int j = 0;
        for (int i = 0; i < invN; i++)
        {
            float targetY = i / (float)(invN - 1);
            while (j < n - 2 && fwd[j + 1] < targetY) j++;
            float y0 = fwd[j], y1 = fwd[j + 1];
            float dy = y1 - y0;
            float t = dy > 1e-6f ? Math.Clamp((targetY - y0) / dy, 0f, 1f) : 0f;
            inv[i] = (j + t) / (n - 1);
        }
        return true;
    }

    private static bool TryReadIccParametric(ReadOnlySpan<byte> data, out IccParametricCurve curve)
    {
        curve = default;
        if (data.Length < 16 || !data[..4].SequenceEqual("para"u8)) return false;
        ushort funcType = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(8, 2));
        const float invS15Fixed16 = 1f / 65536f;
        int paramCount = funcType switch { 0 => 1, 1 => 3, 2 => 4, 3 => 5, 4 => 7, _ => 0 };
        if (paramCount == 0 || 12 + (paramCount * 4) > data.Length) return false;

        float g = BinaryPrimitives.ReadInt32BigEndian(data.Slice(12, 4)) * invS15Fixed16;
        float a = paramCount >= 2 ? BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4)) * invS15Fixed16 : 1f;
        float b = paramCount >= 3 ? BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4)) * invS15Fixed16 : 0f;
        float c = paramCount >= 4 ? BinaryPrimitives.ReadInt32BigEndian(data.Slice(24, 4)) * invS15Fixed16 : 0f;
        float d = paramCount >= 5 ? BinaryPrimitives.ReadInt32BigEndian(data.Slice(28, 4)) * invS15Fixed16 : 0f;
        float e = paramCount >= 6 ? BinaryPrimitives.ReadInt32BigEndian(data.Slice(32, 4)) * invS15Fixed16 : 0f;
        float f = paramCount >= 7 ? BinaryPrimitives.ReadInt32BigEndian(data.Slice(36, 4)) * invS15Fixed16 : 0f;
        if (g <= 0.01f) return false;
        curve = new IccParametricCurve(funcType, g, a, b, c, d, e, f);
        return true;
    }

    private static float EvalIccParametricToLinear(in IccParametricCurve p, float x)
    {
        if (x <= 0f && p.FuncType <= 2) return 0f;
        return p.FuncType switch
        {
            0 => MathF.Pow(MathF.Max(0f, x), p.G),
            1 => x >= (-p.B / MathF.Max(1e-6f, p.A)) ? MathF.Pow(MathF.Max(0f, (p.A * x) + p.B), p.G) : 0f,
            2 => x >= (-p.B / MathF.Max(1e-6f, p.A)) ? MathF.Pow(MathF.Max(0f, (p.A * x) + p.B), p.G) + p.C : p.C,
            3 => x >= p.D ? MathF.Pow(MathF.Max(0f, (p.A * x) + p.B), p.G) : p.C * x,
            4 => x >= p.D ? MathF.Pow(MathF.Max(0f, (p.A * x) + p.B), p.G) + p.E : (p.C * x) + p.F,
            _ => x
        };
    }

    private static float EvalIccParametricFromLinear(in IccParametricCurve p, float y)
    {
        float invG = 1f / p.G;
        if (p.FuncType == 0) return y <= 0f ? 0f : MathF.Pow(y, invG);
        if (p.FuncType == 1) return y <= 0f ? MathF.Max(0f, -p.B / MathF.Max(1e-6f, p.A)) : (MathF.Pow(y, invG) - p.B) / MathF.Max(1e-6f, p.A);
        if (p.FuncType == 2) return y <= p.C ? MathF.Max(0f, -p.B / MathF.Max(1e-6f, p.A)) : (MathF.Pow(y - p.C, invG) - p.B) / MathF.Max(1e-6f, p.A);
        float thresh = p.FuncType == 3 ? p.C * p.D : (p.C * p.D) + p.F;
        if (y < thresh && MathF.Abs(p.C) > 1e-6f)
        {
            return p.FuncType == 3 ? y / p.C : (y - p.F) / p.C;
        }
        float shifted = p.FuncType == 4 ? y - p.E : y;
        return shifted <= 0f ? p.D : (MathF.Pow(shifted, invG) - p.B) / MathF.Max(1e-6f, p.A);
    }

    private static float SampleLut(float[] lut, float t)
    {
        float scaled = t * (lut.Length - 1);
        int i0 = (int)scaled;
        if (i0 >= lut.Length - 1) return lut[^1];
        float frac = scaled - i0;
        return lut[i0] + ((lut[i0 + 1] - lut[i0]) * frac);
    }

    private static bool TryReadIccDescription(ReadOnlySpan<byte> data, out string? description)
    {
        description = null;
        if (data.Length < 12) return false;
        if (data[..4].SequenceEqual("desc"u8))
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
            if (len == 0 || 12L + len > data.Length) return false;
            string s = Encoding.ASCII.GetString(data.Slice(12, (int)len)).Trim('\0', ' ');
            if (s.Length > 0) { description = s; return true; }
            return false;
        }
        if (data[..4].SequenceEqual("mluc"u8) && data.Length >= 28)
        {
            uint count = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
            if (count == 0) return false;
            uint strLen = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(20, 4));
            uint strOff = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(24, 4));
            if (strLen >= 2 && (ulong)strOff + strLen <= (ulong)data.Length)
            {
                string s = Encoding.BigEndianUnicode.GetString(data.Slice((int)strOff, (int)strLen)).Trim('\0', ' ');
                if (s.Length > 0) { description = s; return true; }
            }
        }
        return false;
    }
}
