using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Imaging;

/// <summary>
/// 新世代影像格式（AVIF / HEIF / JPEG XL / DNG / WBMP）純託管入口。
/// <para>
/// <b>編解碼外掛架構</b>：ISOBMFF 容器解析、HEVC <c>hvcC</c> / VPS·SPS·PPS 解析、JPEG XL 容器／<c>SizeHeader</c> 解析與 Adobe DNG / TIFF-EP 標頭解析皆內建於 <c>Morion.Graphics</c>；
/// 純託管 AVIF / HEIF / JXL / DNG 像素編解碼實作已拆分為獨立外掛套件：
/// <c>Morion.Graphics.Codecs.Av1</c>（<c>Av1CodecBootstrap.Register()</c>）、
/// <c>Morion.Graphics.Codecs.Hevc</c>（<c>HevcCodecBootstrap.Register()</c>）、
/// <c>Morion.Graphics.Codecs.Jxl</c>（<c>JxlCodecBootstrap.Register()</c>）與
/// <c>Morion.Graphics.Codecs.Dng</c>（<c>DngCodecBootstrap.Register()</c>），
/// 亦可改用 <c>Morion.Graphics.Hardware</c> 委派 OS／原生編解碼器。
/// 未註冊對應外掛時，編碼會拋出 <see cref="InvalidOperationException"/>，解碼會回傳 <c>false</c>。
/// </para>
/// <para>
/// <b>規格合規標頭與容器</b>：ISOBMFF 容器（<c>ftyp</c>/<c>meta</c>/<c>iloc</c>/<c>ispe</c>/<c>grid</c>/<c>clap</c>/<c>irot</c>/<c>imir</c>/<c>auxl</c>/<c>colr</c> 與 <c>moov</c>/<c>trak</c>/<c>stbl</c>）、
/// HEVC <c>hvcC</c> + VPS/SPS/PPS、JPEG XL 簽章／容器／<c>SizeHeader</c>、Adobe DNG（TIFF/DNG，未壓縮／Deflate／SOF3 Lossless JPEG）、WBMP；
/// 影像尺寸與色彩設定可由任意符合規格的外部檔案（libavif / libheif / libjxl 產生）正確讀出。
/// </para>
/// </summary>
public static partial class NextGenImageCodec
{
    public static byte[] EncodeAvif(ReadOnlySpan<byte> rgba, int width, int height, int quality = 90)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "AVIF dimensions must be positive.");
        int byteLen = checked(width * height * 4);
        if (rgba.Length < byteLen)
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));

        if (!ImageCodec.TryGetSoftwareCodec(ImageFormat.Avif, out ISoftwareImageCodec? codec))
            throw new InvalidOperationException("AVIF software encoder is not registered. Reference Morion.Graphics.Codecs.Av1 and call Av1CodecBootstrap.Register().");

        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: quality);
        if (!codec.TryEncodeRgba(rgba[..byteLen], width, height, in options, out byte[]? encoded, out string? error))
            throw new InvalidOperationException(error ?? "AVIF_ENCODE_FAILED");
        return encoded;
    }

    public static bool TryEncodeAvifInto(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, out int bytesWritten, int quality = 90)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "AVIF dimensions must be positive.");
        int byteLen = checked(width * height * 4);
        if (rgba.Length < byteLen)
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));

        if (!ImageCodec.TryGetSoftwareCodec(ImageFormat.Avif, out ISoftwareImageCodec? codec))
            throw new InvalidOperationException("AVIF software encoder is not registered. Reference Morion.Graphics.Codecs.Av1 and call Av1CodecBootstrap.Register().");

        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: quality);
        return codec.TryEncodeRgbaInto(rgba[..byteLen], width, height, in options, destination, out bytesWritten, out _);
    }

    public static bool TryDecodeAvif(ReadOnlySpan<byte> avifBytes, [NotNullWhen(true)] out RgbaImage? image)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Avif, out ISoftwareImageCodec? codec))
            return codec.TryDecode(avifBytes, out image, out _);
        image = null;
        return false;
    }

    public static bool TryDecodeAvifInto(
        ReadOnlySpan<byte> avifBytes, Span<byte> destinationRgba, out int width, out int height, out bool hasNonOpaqueAlpha)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Avif, out ISoftwareImageCodec? codec))
            return codec.TryDecodeInto(avifBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out _);
        width = height = 0;
        hasNonOpaqueAlpha = false;
        return false;
    }

    public static bool TryDecodeAvifAnimated(ReadOnlySpan<byte> avifBytes, [NotNullWhen(true)] out AnimatedImage? animated)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Avif, out ISoftwareImageCodec? codec))
            return codec.TryDecodeAnimated(avifBytes, out animated, out _);
        animated = null;
        return false;
    }

    public static bool TryOpenAvifAnimation(ReadOnlyMemory<byte> avifBytes, [NotNullWhen(true)] out IAnimatedImageDecoder? decoder)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Avif, out ISoftwareImageCodec? codec))
            return codec.TryOpenAnimation(avifBytes, out decoder, out _);
        decoder = null;
        return false;
    }

    public static byte[] EncodeHeif(ReadOnlySpan<byte> rgba, int width, int height, int quality = 90)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "HEIF dimensions must be positive.");
        int byteLen = checked(width * height * 4);
        if (rgba.Length < byteLen)
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));

        if (!ImageCodec.TryGetSoftwareCodec(ImageFormat.Heif, out ISoftwareImageCodec? codec))
            throw new InvalidOperationException("HEIF_CODEC_NOT_REGISTERED: HEIF software encoder is not registered. Reference Morion.Graphics.Codecs.Hevc and call HevcCodecBootstrap.Register().");

        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: quality);
        if (!codec.TryEncodeRgba(rgba[..byteLen], width, height, in options, out byte[]? encoded, out string? error))
            throw new InvalidOperationException(error ?? "HEIF_ENCODE_FAILED");
        return encoded;
    }

    public static bool TryEncodeHeifInto(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, out int bytesWritten, int quality = 90)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "HEIF dimensions must be positive.");
        int byteLen = checked(width * height * 4);
        if (rgba.Length < byteLen)
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));
        if (!ImageCodec.TryGetSoftwareCodec(ImageFormat.Heif, out ISoftwareImageCodec? codec))
            throw new InvalidOperationException("HEIF_CODEC_NOT_REGISTERED: HEIF software encoder is not registered. Reference Morion.Graphics.Codecs.Hevc and call HevcCodecBootstrap.Register().");
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: quality);
        return codec.TryEncodeRgbaInto(rgba[..byteLen], width, height, in options, destination, out bytesWritten, out _);
    }

    public static bool TryDecodeHeif(ReadOnlySpan<byte> heifBytes, [NotNullWhen(true)] out RgbaImage? image)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Heif, out ISoftwareImageCodec? codec))
            return codec.TryDecode(heifBytes, out image, out _);
        image = null;
        return false;
    }

    public static bool TryDecodeHeifInto(
        ReadOnlySpan<byte> heifBytes, Span<byte> destinationRgba, out int width, out int height, out bool hasNonOpaqueAlpha)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Heif, out ISoftwareImageCodec? codec))
            return codec.TryDecodeInto(heifBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out _);
        width = height = 0;
        hasNonOpaqueAlpha = false;
        return false;
    }

    public static bool TryDecodeHeifAnimated(ReadOnlySpan<byte> heifBytes, [NotNullWhen(true)] out AnimatedImage? animated)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Heif, out ISoftwareImageCodec? codec))
            return codec.TryDecodeAnimated(heifBytes, out animated, out _);
        animated = null;
        return false;
    }

    public static bool TryOpenHeifAnimation(ReadOnlyMemory<byte> heifBytes, [NotNullWhen(true)] out IAnimatedImageDecoder? decoder)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Heif, out ISoftwareImageCodec? codec))
            return codec.TryOpenAnimation(heifBytes, out decoder, out _);
        decoder = null;
        return false;
    }

    public static byte[] EncodeJxl(ReadOnlySpan<byte> rgba, int width, int height, bool wrapContainer = false, int quality = 100)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "JXL dimensions must be positive.");
        int byteLen = checked(width * height * 4);
        if (rgba.Length < byteLen)
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));

        if (!ImageCodec.TryGetSoftwareCodec(ImageFormat.Jxl, out ISoftwareImageCodec? codec))
            throw new InvalidOperationException("JXL_CODEC_NOT_REGISTERED: JXL software encoder is not registered. Reference Morion.Graphics.Codecs.Jxl and call JxlCodecBootstrap.Register().");

        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: quality);
        if (!codec.TryEncodeRgba(rgba[..byteLen], width, height, in options, out byte[]? encoded, out string? error))
            throw new InvalidOperationException(error ?? "JXL_ENCODE_FAILED");

        if (wrapContainer && !JxlContainerParser.IsContainer(encoded) && JxlContainerParser.IsBareCodestream(encoded))
            return JxlContainerParser.WrapInContainer(encoded);
        return encoded;
    }

    public static bool TryEncodeJxlInto(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, out int bytesWritten,
        bool wrapContainer = false, int quality = 100)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "JXL dimensions must be positive.");
        int byteLen = checked(width * height * 4);
        if (rgba.Length < byteLen)
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));
        if (!ImageCodec.TryGetSoftwareCodec(ImageFormat.Jxl, out ISoftwareImageCodec? codec))
            throw new InvalidOperationException("JXL_CODEC_NOT_REGISTERED: JXL software encoder is not registered. Reference Morion.Graphics.Codecs.Jxl and call JxlCodecBootstrap.Register().");
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: quality);
        if (!wrapContainer)
            return codec.TryEncodeRgbaInto(rgba[..byteLen], width, height, in options, destination, out bytesWritten, out _);
        if (destination.Length <= 40) { bytesWritten = 0; return false; }
        byte[] bare = System.Buffers.ArrayPool<byte>.Shared.Rent(destination.Length - 40);
        try
        {
            if (!codec.TryEncodeRgbaInto(rgba[..byteLen], width, height, in options, bare.AsSpan(0, destination.Length - 40), out int bareLen, out _))
            {
                bytesWritten = 0;
                return false;
            }
            byte[] wrapped = JxlContainerParser.WrapInContainer(bare.AsSpan(0, bareLen));
            if (destination.Length < wrapped.Length) { bytesWritten = 0; return false; }
            wrapped.CopyTo(destination);
            bytesWritten = wrapped.Length;
            return true;
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(bare); }
    }

    public static bool TryDecodeJxl(ReadOnlySpan<byte> jxlBytes, [NotNullWhen(true)] out RgbaImage? image)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Jxl, out ISoftwareImageCodec? codec))
            return codec.TryDecode(jxlBytes, out image, out _);
        image = null;
        return false;
    }

    public static bool TryDecodeJxlInto(
        ReadOnlySpan<byte> jxlBytes, Span<byte> destinationRgba, out int width, out int height, out bool hasNonOpaqueAlpha)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Jxl, out ISoftwareImageCodec? codec))
            return codec.TryDecodeInto(jxlBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out _);
        width = height = 0;
        hasNonOpaqueAlpha = false;
        return false;
    }

    public static bool TryDecodeJxlAnimated(ReadOnlySpan<byte> jxlBytes, [NotNullWhen(true)] out AnimatedImage? animated)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Jxl, out ISoftwareImageCodec? codec))
            return codec.TryDecodeAnimated(jxlBytes, out animated, out _);
        animated = null;
        return false;
    }

    public static bool TryOpenJxlAnimation(ReadOnlyMemory<byte> jxlBytes, [NotNullWhen(true)] out IAnimatedImageDecoder? decoder)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Jxl, out ISoftwareImageCodec? codec))
            return codec.TryOpenAnimation(jxlBytes, out decoder, out _);
        decoder = null;
        return false;
    }

    public static byte[] EncodeDng(ReadOnlySpan<byte> rgba, int width, int height, bool bayerCfa = true, bool useDeflate = false, bool bigEndian = false, int orientation = 1)
    {
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
            throw new ArgumentOutOfRangeException(nameof(width), "DNG dimensions must be between 1 and 16384.");
        int byteLen = checked(width * height * 4);
        if (rgba.Length < byteLen)
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));

        if (!ImageCodec.TryGetSoftwareCodec(ImageFormat.Dng, out ISoftwareImageCodec? codec))
            throw new InvalidOperationException("DNG_CODEC_NOT_REGISTERED: DNG software encoder is not registered. Reference Morion.Graphics.Codecs.Dng and call DngCodecBootstrap.Register().");

        if (codec is IDngSoftwareImageCodec dngCodec)
            return dngCodec.EncodeDng(rgba[..byteLen], width, height, bayerCfa, useDeflate, bigEndian, orientation);

        var img = new RgbaImage(width, height, rgba[..byteLen].ToArray());
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        if (!codec.TryEncode(img, in options, out byte[]? encoded, out string? error))
            throw new InvalidOperationException(error ?? "DNG_ENCODE_FAILED");
        return encoded;
    }

    public static bool TryEncodeDngInto(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, out int bytesWritten,
        bool bayerCfa = true, bool useDeflate = false, bool bigEndian = false, int orientation = 1)
    {
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
            throw new ArgumentOutOfRangeException(nameof(width), "DNG dimensions must be between 1 and 16384.");
        int byteLen = checked(width * height * 4);
        if (rgba.Length < byteLen)
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));
        if (!ImageCodec.TryGetSoftwareCodec(ImageFormat.Dng, out ISoftwareImageCodec? codec))
            throw new InvalidOperationException("DNG_CODEC_NOT_REGISTERED: DNG software encoder is not registered. Reference Morion.Graphics.Codecs.Dng and call DngCodecBootstrap.Register().");
        if (codec is IDngSoftwareImageCodec dngCodec)
            return dngCodec.TryEncodeDngInto(rgba[..byteLen], width, height, destination, out bytesWritten, bayerCfa, useDeflate, bigEndian, orientation);
        var options = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        return codec.TryEncodeRgbaInto(rgba[..byteLen], width, height, in options, destination, out bytesWritten, out _);
    }

    public static bool TryDecodeDng(ReadOnlySpan<byte> dngBytes, [NotNullWhen(true)] out RgbaImage? image)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Dng, out ISoftwareImageCodec? codec))
            return codec.TryDecode(dngBytes, out image, out _);
        image = null;
        return false;
    }

    public static bool TryDecodeDngInto(
        ReadOnlySpan<byte> dngBytes, Span<byte> destinationRgba, out int width, out int height)
    {
        if (ImageCodec.TryGetSoftwareCodec(ImageFormat.Dng, out ISoftwareImageCodec? codec))
            return codec.TryDecodeInto(dngBytes, destinationRgba, out width, out height, out _, out _);
        width = height = 0;
        return false;
    }

    public static bool IsDng(ReadOnlySpan<byte> data) =>
        DngContainerParser.IsDng(data);

    public static bool TryParseDngDimensions(ReadOnlySpan<byte> data, out int width, out int height) =>
        DngContainerParser.TryParseDimensions(data, out width, out height);

    public static bool IsAvif(ReadOnlySpan<byte> data) =>
        TryMatchIsoBmffBrand(data, isAvif: true);

    public static bool IsHeif(ReadOnlySpan<byte> data) =>
        TryMatchIsoBmffBrand(data, isAvif: false);

    internal static bool TryDetectIsoBmffImageFormat(ReadOnlySpan<byte> data, out ImageFormat format)
    {
        format = ImageFormat.Unknown;
        if (data.Length < 12) return false;
        uint size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(0, 4));
        if (size < 12 || size > (uint)data.Length) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4)) != TagFtyp) return false;

        uint major = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
        if (IsAvifBrand(major)) { format = ImageFormat.Avif; return true; }
        if (IsHeifBrand(major)) { format = ImageFormat.Heif; return true; }

        if (major is BrandMif1 or BrandMsf1)
        {
            for (int off = 16; off + 4 <= (int)size; off += 4)
            {
                uint compat = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(off, 4));
                if (IsAvifBrand(compat)) { format = ImageFormat.Avif; return true; }
                if (IsHeifBrand(compat)) { format = ImageFormat.Heif; return true; }
            }
        }
        return false;
    }

    public static bool IsJxl(ReadOnlySpan<byte> data) =>
        JxlContainerParser.IsBareCodestream(data) || JxlContainerParser.IsContainer(data);

    public static bool IsWbmp(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5 || data[0] != 0 || data[1] != 0) return false;
        int pos = 2;
        if (!TryReadUintVar(data, ref pos, out int w) || !TryReadUintVar(data, ref pos, out int h)) return false;
        if (w <= 0 || h <= 0 || w > 16384 || h > 16384) return false;
        long expected = (long)pos + (((long)(w + 7) >> 3) * h);
        return expected == data.Length;
    }

    /// <summary>
    /// 解析 ISOBMFF（HEIF / AVIF）主要影像的<b>輸出尺寸</b>：優先採用 <c>pitm</c> 指定之主要項目的 <c>ispe</c>（含 <c>grid</c> 輸出尺寸）並套用 <c>clap</c>、<c>irot</c>；
    /// 無法解析主要項目時才退回掃描第一個 <c>ispe</c> 屬性。
    /// </summary>
    public static bool TryParseIsoBmffDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (IsoBmffFastView.TryParsePrimary(data, out IsoBmffView view))
        {
            if (view.Width > 0 && view.Height > 0)
            {
                IsoBmffGridHelper.ComputeOutputSize(
                    view.Width, view.Height, view.HasClap, view.ClapWidth, view.ClapHeight, view.RotationDegrees,
                    out width, out height);
                return true;
            }
        }
        else if (view.NeedsFullFallback && IsoBmffContainer.TryParse(data, out IsoBmffParsedItem? item) && item.Width > 0 && item.Height > 0)
        {
            IsoBmffGridHelper.ComputeOutputSize(item.Width, item.Height, item.CleanAperture, item.RotationDegrees, out width, out height);
            return true;
        }
        if (ScanIsoBoxesForIspe(data, out width, out height))
            return true;
        if (IsoBmffTrackParser.TryParse(data, out IsoBmffMovieInfo? movie) &&
            movie.PrimaryVisualTrack is { Width: > 0, Height: > 0 } track)
        {
            IsoBmffGridHelper.ComputeOutputSize(track.Width, track.Height, track.CleanAperture, track.RotationDegrees, out width, out height);
            return true;
        }
        return false;
    }

    /// <summary>
    /// 解析 JXL 影像尺寸（ISO/IEC 18181-1 <c>SizeHeader</c>），支援 <c>0xFF 0x0A</c> 裸碼流與 ISOBMFF 容器（<c>jxlc</c> / <c>jxlp</c>）。
    /// 這是 100% 規格合規的標頭解析，與像素是否可由純託管解碼無關。
    /// </summary>
    public static bool TryParseJxlDimensions(ReadOnlySpan<byte> data, out int width, out int height) =>
        JxlContainerParser.TryReadDimensions(data, out width, out height);
    public static byte[] EncodeWbmp(ReadOnlySpan<byte> rgba, int width, int height)
    {
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
            throw new ArgumentOutOfRangeException(nameof(width), "WBMP dimensions must be between 1 and 16384.");
        if (rgba.Length < width * height * 4)
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));

        using var ms = new MemoryStream(64 + (((width + 7) >> 3) * height));
        ms.WriteByte(0); // TypeField = 0
        ms.WriteByte(0); // FixHeaderField = 0
        WriteUintVar(ms, width);
        WriteUintVar(ms, height);

        int rowBytes = (width + 7) >> 3;
        byte[] row = new byte[rowBytes];
        for (int y = 0; y < height; y++)
        {
            Array.Clear(row);
            int srcRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int o = srcRow + (x * 4);
                int luma = ((77 * rgba[o]) + (150 * rgba[o + 1]) + (29 * rgba[o + 2])) >> 8;
                if (luma >= 128) row[x >> 3] |= (byte)(0x80 >> (x & 7));
            }
            ms.Write(row);
        }
        return ms.ToArray();
    }

    public static bool TryDecodeWbmp(ReadOnlySpan<byte> data, [NotNullWhen(true)] out RgbaImage? image)
    {
        image = null;
        if (data.Length < 5 || data[0] != 0 || data[1] != 0) return false;
        int pos = 2;
        if (!TryReadUintVar(data, ref pos, out int w) || !TryReadUintVar(data, ref pos, out int h)) return false;
        if (w <= 0 || h <= 0 || (long)w * h > RgbaImage.MaxPixelCount) return false;

        int rowBytes = (w + 7) >> 3;
        if ((long)pos + ((long)rowBytes * h) > data.Length) return false;

        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int srcRow = pos + (y * rowBytes);
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                bool white = (data[srcRow + (x >> 3)] & (0x80 >> (x & 7))) != 0;
                byte v = white ? (byte)255 : (byte)0;
                int d = dstRow + (x * 4);
                rgba[d] = v; rgba[d + 1] = v; rgba[d + 2] = v; rgba[d + 3] = 255;
            }
        }
        image = new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: false);
        return true;
    }

    private const uint TagFtyp = 0x66747970; // 'ftyp'
    private const uint BrandAvif = 0x61766966; // 'avif'
    private const uint BrandAvis = 0x61766973; // 'avis'
    private const uint BrandHeic = 0x68656963; // 'heic'
    private const uint BrandHeix = 0x68656978; // 'heix'
    private const uint BrandHevc = 0x68657663; // 'hevc'
    private const uint BrandHevx = 0x68657678; // 'hevx'
    private const uint BrandHevm = 0x6865766D; // 'hevm'
    private const uint BrandHevs = 0x68657673; // 'hevs'
    private const uint BrandHeim = 0x6865696D; // 'heim'
    private const uint BrandHeis = 0x68656973; // 'heis'
    private const uint BrandMif1 = 0x6D696631; // 'mif1'
    private const uint BrandMsf1 = 0x6D736631; // 'msf1'

    private static bool IsAvifBrand(uint brand) => brand is BrandAvif or BrandAvis;

    private static bool IsHeifBrand(uint brand) =>
        brand is BrandHeic or BrandHeix or BrandHevc or BrandHevx or BrandHeim or BrandHeis or BrandHevm or BrandHevs;

    private static bool TryMatchIsoBmffBrand(ReadOnlySpan<byte> data, bool isAvif)
    {
        if (data.Length < 12) return false;
        uint size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(0, 4));
        if (size < 12 || size > (uint)data.Length) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4)) != TagFtyp) return false;

        uint major = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
        if (isAvif && IsAvifBrand(major)) return true;
        if (!isAvif && IsHeifBrand(major)) return true;

        if (major is BrandMif1 or BrandMsf1)
        {
            for (int off = 16; off + 4 <= (int)size; off += 4)
            {
                uint compat = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(off, 4));
                if (isAvif && IsAvifBrand(compat)) return true;
                if (!isAvif && IsHeifBrand(compat)) return true;
            }
        }
        return false;
    }

    private static bool ScanIsoBoxesForIspe(ReadOnlySpan<byte> span, out int w, out int h, int depth = 0)
    {
        w = h = 0;
        if (depth > 16) return false;
        int pos = 0;
        while (pos + 8 <= span.Length)
        {
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(pos, 4));
            ulong size = size32 == 0 ? (ulong)(span.Length - pos) : size32;
            int hdrLen = 8;
            if (size == 1 && pos + 16 <= span.Length)
            {
                size = BinaryPrimitives.ReadUInt64BigEndian(span.Slice(pos + 8, 8));
                hdrLen = 16;
            }
            if (size < (ulong)hdrLen || size > (ulong)(span.Length - pos)) break;

            uint tag = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(pos + 4, 4));
            ReadOnlySpan<byte> payload = span.Slice(pos + hdrLen, (int)size - hdrLen);
            if (tag == 0x69737065 && payload.Length >= 12) // 'ispe'
            {
                w = (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4));
                h = (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(8, 4));
                return w > 0 && h > 0;
            }
            if (tag == 0x6D657461 && payload.Length > 4) // 'meta' FullBox
            {
                if (ScanIsoBoxesForIspe(payload[4..], out w, out h, depth + 1)) return true;
            }
            else if (tag is 0x69707270 or 0x6970636F) // 'iprp' or 'ipco'
            {
                if (ScanIsoBoxesForIspe(payload, out w, out h, depth + 1)) return true;
            }
            pos += (int)size;
        }
        return false;
    }

    private static bool TryReadUintVar(ReadOnlySpan<byte> data, ref int pos, out int value)
    {
        value = 0;
        for (int i = 0; i < 4 && pos < data.Length; i++)
        {
            byte b = data[pos++];
            value = (value << 7) | (b & 0x7F);
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }

    private static void WriteUintVar(MemoryStream ms, int value)
    {
        Span<byte> tmp = stackalloc byte[4];
        int n = 0;
        uint v = (uint)value;
        do
        {
            byte cont = n > 0 ? (byte)0x80 : (byte)0;
            tmp[n++] = (byte)((v & 0x7Fu) | cont);
            v >>= 7;
        } while (v > 0 && n < 4);
        for (int i = n - 1; i >= 0; i--) ms.WriteByte(tmp[i]);
    }
}
