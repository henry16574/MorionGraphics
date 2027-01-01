using System.Runtime.CompilerServices;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging;

/// <summary>HDR → LDR 色調映射演算法。</summary>
public enum HdrTonemapAlgorithm : byte
{
    /// <summary>Reinhard 全域與局部適應色調映射。</summary>
    Reinhard = 0,
    /// <summary>Drago 自適應對數色調映射。</summary>
    Drago = 1,
    /// <summary>Mantiuk 感知對比度梯度域色調映射。</summary>
    Mantiuk = 2,
    /// <summary>Durand 雙邊濾波基底/細節層分離色調映射。</summary>
    Durand = 3
}

/// <summary>HDR 色調映射統一參數結構（零配置值型別）。</summary>
public readonly record struct HdrTonemapOptions(
    HdrTonemapAlgorithm Algorithm = HdrTonemapAlgorithm.Reinhard,
    float Gamma = 2.2f,
    float Intensity = 0f,
    float LightAdaptation = 1f,
    float ColorAdaptation = 0f,
    float Saturation = 1f,
    float DragoBias = 0.85f,
    float MantiukScale = 0.7f,
    float DurandContrast = 4f,
    float DurandSigmaSpace = 2f,
    float DurandSigmaColor = 2f)
{
    public static HdrTonemapOptions DefaultReinhard => new(HdrTonemapAlgorithm.Reinhard, Gamma: 2.2f);
    public static HdrTonemapOptions DefaultDrago => new(HdrTonemapAlgorithm.Drago, Gamma: 2.2f);
    public static HdrTonemapOptions DefaultMantiuk => new(HdrTonemapAlgorithm.Mantiuk, Gamma: 2.2f);
    public static HdrTonemapOptions DefaultDurand => new(HdrTonemapAlgorithm.Durand, Gamma: 2.2f);
}

/// <summary>
/// 純託管、零外部相依、穩態 0 B 配置之 HDR 色調映射器（支援 Reinhard / Drago / Mantiuk / Durand，
/// 支援 3 通道 RGB/BGR 與 4 通道 RGBA/BGRA 線性浮點資料）。
/// </summary>
public static partial class HdrTonemapper
{
    private const float HdrEps = 1e-6f;
    private const int MaxDurandRadius = 12;

    /// <summary>將線性浮點 HDR 影像色調映射並寫入浮點 LDR 緩衝區 <c>[0, 1]</c>（若為 4 通道則保留 Alpha）。</summary>
    public static void TonemapToFloatInto(
        ReadOnlySpan<float> srcHdr, int width, int height, int channels,
        Span<float> dstLdr, in HdrTonemapOptions options,
        int srcRowElements = 0, int dstRowElements = 0, bool isBgr = false)
    {
        ValidateFloatCall(srcHdr, width, height, channels, dstLdr, in options, srcRowElements, dstRowElements, out int sStride, out int dStride);
        switch (options.Algorithm)
        {
            case HdrTonemapAlgorithm.Reinhard:
                TonemapReinhardCore(srcHdr, sStride, width, height, channels, dstLdr, dStride, default, 0, isByteDst: false, in options, isBgr);
                break;
            case HdrTonemapAlgorithm.Drago:
                TonemapDragoCore(srcHdr, sStride, width, height, channels, dstLdr, dStride, default, 0, isByteDst: false, in options, isBgr);
                break;
            case HdrTonemapAlgorithm.Mantiuk:
                TonemapMantiukCore(srcHdr, sStride, width, height, channels, dstLdr, dStride, default, 0, isByteDst: false, in options, isBgr);
                break;
            case HdrTonemapAlgorithm.Durand:
                TonemapDurandCore(srcHdr, sStride, width, height, channels, dstLdr, dStride, default, 0, isByteDst: false, in options, isBgr);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(options), options.Algorithm, "Unsupported HdrTonemapAlgorithm.");
        }
    }

    /// <summary>將線性浮點 HDR 影像色調映射並寫入 8-bit 緩衝區（通道數與輸入相同）。</summary>
    public static void TonemapToByteInto(
        ReadOnlySpan<float> srcHdr, int width, int height, int channels,
        Span<byte> dstLdr, in HdrTonemapOptions options,
        int srcRowElements = 0, int dstRowBytes = 0, bool isBgr = false)
    {
        ValidateByteCall(srcHdr, width, height, channels, dstLdr, in options, srcRowElements, dstRowBytes, out int sStride, out int dStride);
        switch (options.Algorithm)
        {
            case HdrTonemapAlgorithm.Reinhard:
                TonemapReinhardCore(srcHdr, sStride, width, height, channels, default, 0, dstLdr, dStride, isByteDst: true, in options, isBgr);
                break;
            case HdrTonemapAlgorithm.Drago:
                TonemapDragoCore(srcHdr, sStride, width, height, channels, default, 0, dstLdr, dStride, isByteDst: true, in options, isBgr);
                break;
            case HdrTonemapAlgorithm.Mantiuk:
                TonemapMantiukCore(srcHdr, sStride, width, height, channels, default, 0, dstLdr, dStride, isByteDst: true, in options, isBgr);
                break;
            case HdrTonemapAlgorithm.Durand:
                TonemapDurandCore(srcHdr, sStride, width, height, channels, default, 0, dstLdr, dStride, isByteDst: true, in options, isBgr);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(options), options.Algorithm, "Unsupported HdrTonemapAlgorithm.");
        }
    }

    /// <summary>將線性浮點 <see cref="Pixmap"/>（<see cref="PixelFormat.RgbF32"/> 或 <see cref="PixelFormat.RgbaF32"/>）色調映射為 8-bit <see cref="RgbaImage"/>。</summary>
    public static RgbaImage TonemapToRgbaImage(Pixmap hdrPixmap, in HdrTonemapOptions options)
    {
        ArgumentNullException.ThrowIfNull(hdrPixmap);
        if (hdrPixmap.Info.Format is not (PixelFormat.RgbF32 or PixelFormat.RgbaF32))
            throw new NotSupportedException($"HdrTonemapper expects RgbF32 or RgbaF32 Pixmap, got {hdrPixmap.Info.Format}.");
        if ((hdrPixmap.RowBytes & 3) != 0)
            throw new ArgumentException("RowBytes must be 4-byte aligned for float pixel formats.", nameof(hdrPixmap));

        int w = hdrPixmap.Width;
        int h = hdrPixmap.Height;
        int ch = hdrPixmap.Info.Format == PixelFormat.RgbaF32 ? 4 : 3;
        ReadOnlySpan<float> srcF = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(hdrPixmap.ReadOnlySpan);
        int srcRowElems = hdrPixmap.RowBytes / sizeof(float);

        byte[] rgba = GC.AllocateUninitializedArray<byte>(checked(w * h * 4));
        if (ch == 4)
        {
            TonemapToByteInto(srcF, w, h, 4, rgba, in options, srcRowElems, w * 4, isBgr: false);
            return new RgbaImage(w, h, rgba, RgbaImage.HasAnyNonOpaqueAlpha(rgba, w, h));
        }

        byte[] rgb = System.Buffers.ArrayPool<byte>.Shared.Rent(checked(w * h * 3));
        try
        {
            TonemapToByteInto(srcF, w, h, 3, rgb.AsSpan(0, w * h * 3), in options, srcRowElems, w * 3, isBgr: false);
            int pxCount = w * h;
            for (int i = 0; i < pxCount; i++)
            {
                int si = i * 3, di = i * 4;
                rgba[di] = rgb[si];
                rgba[di + 1] = rgb[si + 1];
                rgba[di + 2] = rgb[si + 2];
                rgba[di + 3] = 255;
            }
            return new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: false);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rgb, clearArray: false);
        }
    }

    private static void ValidateCommon(int w, int h, int ch, in HdrTonemapOptions options)
    {
        if (w <= 0 || h <= 0) throw new ArgumentOutOfRangeException(nameof(w), "Dimensions must be positive.");
        if (ch is not (3 or 4)) throw new ArgumentOutOfRangeException(nameof(ch), ch, "Channels must be 3 or 4.");
        if (!(options.Gamma > 0f && float.IsFinite(options.Gamma)))
            throw new ArgumentOutOfRangeException(nameof(options), options.Gamma, "Gamma must be finite and greater than zero.");
    }

    private static void ValidateFloatCall(
        ReadOnlySpan<float> src, int w, int h, int ch, Span<float> dst, in HdrTonemapOptions options,
        int srcRowElems, int dstRowElems, out int sStride, out int dStride)
    {
        ValidateCommon(w, h, ch, in options);
        int minRow = checked(w * ch);
        sStride = srcRowElems <= 0 ? minRow : srcRowElems;
        dStride = dstRowElems <= 0 ? minRow : dstRowElems;
        if (sStride < minRow || src.Length < ((long)(h - 1) * sStride) + minRow)
            throw new ArgumentException("Source HDR buffer is too small.", nameof(src));
        if (dStride < minRow || dst.Length < ((long)(h - 1) * dStride) + minRow)
            throw new ArgumentException("Destination LDR buffer is too small.", nameof(dst));
        if (src.Overlaps(dst))
            throw new InvalidOperationException("Source and destination buffers must not overlap.");
    }

    private static void ValidateByteCall(
        ReadOnlySpan<float> src, int w, int h, int ch, Span<byte> dst, in HdrTonemapOptions options,
        int srcRowElems, int dstRowBytes, out int sStride, out int dStride)
    {
        ValidateCommon(w, h, ch, in options);
        int minRow = checked(w * ch);
        sStride = srcRowElems <= 0 ? minRow : srcRowElems;
        dStride = dstRowBytes <= 0 ? minRow : dstRowBytes;
        if (sStride < minRow || src.Length < ((long)(h - 1) * sStride) + minRow)
            throw new ArgumentException("Source HDR buffer is too small.", nameof(src));
        if (dStride < minRow || dst.Length < ((long)(h - 1) * dStride) + minRow)
            throw new ArgumentException("Destination LDR buffer is too small.", nameof(dst));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SanitizeHdr(float v) => float.IsFinite(v) && v > 0f ? v : 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ApplyGamma(float v, float invGamma)
    {
        float c = Math.Clamp(v, 0f, 1f);
        return MathF.Abs(invGamma - 1f) < 1e-6f ? c : MathF.Pow(c, invGamma);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WritePixel(
        Span<float> dfRow, Span<byte> dbRow, bool isByteDst, int idx, int ch,
        float c0, float c1, float c2, float alpha)
    {
        if (isByteDst)
        {
            dbRow[idx] = (byte)Math.Clamp((int)MathF.Round(c0 * 255f), 0, 255);
            dbRow[idx + 1] = (byte)Math.Clamp((int)MathF.Round(c1 * 255f), 0, 255);
            dbRow[idx + 2] = (byte)Math.Clamp((int)MathF.Round(c2 * 255f), 0, 255);
            if (ch == 4) dbRow[idx + 3] = (byte)Math.Clamp((int)MathF.Round(alpha * 255f), 0, 255);
        }
        else
        {
            dfRow[idx] = c0;
            dfRow[idx + 1] = c1;
            dfRow[idx + 2] = c2;
            if (ch == 4) dfRow[idx + 3] = alpha;
        }
    }
}
