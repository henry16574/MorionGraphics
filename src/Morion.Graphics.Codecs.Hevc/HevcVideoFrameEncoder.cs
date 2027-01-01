using System.Buffers;
using System.Buffers.Binary;
using Morion.Graphics.Codecs.Hevc.Core;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Hevc;

/// <summary>
/// 純託管 ITU-T H.265（<c>hvc1</c> 與 <c>hev1</c>）逐影格視訊編碼器，封裝 <see cref="HevcSpecIntraEncoder"/>
/// 輸出合規 <c>hvcC</c> 與 4 位元組長度前綴 NALUs。
/// <c>hev1</c> 模式會於關鍵影格樣本前內嵌 VPS／SPS／PPS，符合 ISO/IEC 14496-15 規範。
/// </summary>
public sealed class HevcVideoFrameEncoder : IVideoFrameEncoder
{
    private const int MaxDimension = 65536;
    private const int HvcCScratchSize = 512;

    private readonly string _codecFourCc;
    private readonly bool _emitInBandParameterSets;
    private VideoEncodeConfig _config;
    private int _quality = 80;
    private byte[] _codecConfig = [];
    private byte[]? _rgbaScratch;
    private bool _configured;
    private bool _disposed;

    /// <summary>建立指定 FourCC（<c>hvc1</c> 或 <c>hev1</c>）之純託管 HEVC 視訊影格編碼器。</summary>
    public HevcVideoFrameEncoder(string codecFourCc = "hvc1")
    {
        if (codecFourCc is not ("hvc1" or "hev1"))
            throw new ArgumentException($"Unsupported HEVC FourCC '{codecFourCc}'. Expected 'hvc1' or 'hev1'.", nameof(codecFourCc));

        _codecFourCc = codecFourCc;
        _emitInBandParameterSets = string.Equals(codecFourCc, "hev1", StringComparison.Ordinal);
    }

    /// <summary>輸出之 FourCC（<c>hvc1</c> 或 <c>hev1</c>）。</summary>
    public string CodecFourCc => _codecFourCc;

    /// <summary>純託管軟體實作，固定回傳 <see langword="false"/>。</summary>
    public bool IsHardwareAccelerated => false;

    /// <summary>編碼首幀後產出之 <c>hvcC</c> 設定記錄；尚未編碼前為空。</summary>
    public ReadOnlyMemory<byte> CodecConfiguration => _codecConfig;

    /// <summary>套用並驗證 HEVC 編碼組態。</summary>
    public bool TryConfigure(in VideoEncodeConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!string.Equals(config.CodecFourCc, _codecFourCc, StringComparison.Ordinal))
            return false;

        if (config.Width <= 0 || config.Height <= 0 || config.Width > MaxDimension || config.Height > MaxDimension)
            return false;

        if ((long)config.Width * config.Height * 4L > int.MaxValue)
            return false;

        if (config.FpsNumerator <= 0 || config.FpsDenominator <= 0)
            return false;

        if (!TryGetBytesPerPixel(config.InputFormat, out _))
            return false;

        int newRgbaLen = config.Width * config.Height * 4;
        byte[]? existingScratch = _rgbaScratch;
        if (existingScratch is not null && existingScratch.Length > 256 * 1024 && existingScratch.Length > (long)newRgbaLen * 4L)
        {
            _rgbaScratch = null;
            ArrayPool<byte>.Shared.Return(existingScratch);
        }

        _config = config;
        _quality = Math.Clamp(config.Quality, 1, 100);
        _codecConfig = [];
        _configured = true;
        return true;
    }

    /// <summary>將單一輸入影格編碼為 4 位元組長度前綴 HEVC NALU 封包（All-Intra Keyframe）。</summary>
    public bool TryEncodeFrame(
        ReadOnlySpan<byte> pixels,
        int rowBytes,
        PixelFormat format,
        long pts,
        bool forceKeyFrame,
        out EncodedVideoFrame encoded)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        encoded = default;

        if (!_configured)
            return false;

        if (!TryGetBytesPerPixel(format, out int bpp))
            return false;

        if (rowBytes < 0)
            return false;

        int width = _config.Width;
        int height = _config.Height;
        int minRowBytes = width * bpp;
        int stride = rowBytes == 0 ? minRowBytes : rowBytes;
        if (stride < minRowBytes)
            return false;

        long requiredBytes = ((long)(height - 1) * stride) + minRowBytes;
        if (pixels.Length < requiredBytes)
            return false;

        _ = forceKeyFrame;
        ReadOnlySpan<byte> rgba = PrepareRgbaInput(pixels, width, height, stride, minRowBytes, format);

        Span<byte> hvcCBuf = stackalloc byte[HvcCScratchSize];
        int primaryLen = HevcSpecIntraEncoder.EncodeRgbaPooled(
            rgba,
            width,
            height,
            _quality,
            hvcCBuf,
            out int hvcCLen,
            out _,
            out _,
            out _,
            out _,
            out byte[] rentedPrimary);

        byte[] payload;
        try
        {
            ReadOnlySpan<byte> hvcCSpan = hvcCBuf[..hvcCLen];
            if (_codecConfig.Length == 0 || !_codecConfig.AsSpan().SequenceEqual(hvcCSpan))
                _codecConfig = hvcCSpan.ToArray();

            ReadOnlySpan<byte> primarySpan = rentedPrimary.AsSpan(0, primaryLen);
            if (_emitInBandParameterSets)
            {
                payload = BuildHev1Payload(hvcCSpan, primarySpan);
            }
            else
            {
                payload = GC.AllocateUninitializedArray<byte>(primarySpan.Length);
                primarySpan.CopyTo(payload);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedPrimary);
        }

        encoded = new EncodedVideoFrame(payload, pts, pts, IsKeyFrame: true, CodecConfiguration: _codecConfig);
        return true;
    }

    /// <summary>All-Intra 編碼器無延遲佇列，固定回傳 <see langword="false"/>。</summary>
    public bool TryFlush(out EncodedVideoFrame encoded)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        encoded = default;
        return false;
    }

    /// <summary>歸還內部暫存緩衝並標記實例已處置（可重複呼叫）。</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _configured = false;
        _codecConfig = [];

        byte[]? scratch = _rgbaScratch;
        _rgbaScratch = null;
        if (scratch is not null)
            ArrayPool<byte>.Shared.Return(scratch);
    }

    private ReadOnlySpan<byte> PrepareRgbaInput(
        ReadOnlySpan<byte> pixels,
        int width,
        int height,
        int stride,
        int minRowBytes,
        PixelFormat format)
    {
        int rgbaLen = width * height * 4;
        if (format == PixelFormat.Rgba8888 && stride == minRowBytes)
            return pixels[..rgbaLen];

        byte[]? scratch = _rgbaScratch;
        if (scratch is null || scratch.Length < rgbaLen)
        {
            if (scratch is not null)
                ArrayPool<byte>.Shared.Return(scratch);
            scratch = ArrayPool<byte>.Shared.Rent(rgbaLen);
            _rgbaScratch = scratch;
        }

        Span<byte> dst = scratch.AsSpan(0, rgbaLen);
        var srcInfo = new PixmapInfo(width, height, format, AlphaType.Unpremultiplied);
        var dstInfo = new PixmapInfo(width, height, PixelFormat.Rgba8888, AlphaType.Unpremultiplied);
        PixelConverter.Convert(pixels, in srcInfo, dst, in dstInfo, stride, width * 4);
        return dst;
    }

    private static byte[] BuildHev1Payload(ReadOnlySpan<byte> hvcC, ReadOnlySpan<byte> primaryNalus)
    {
        int prefixLen = MeasureInBandParameterSetBytes(hvcC);
        if (prefixLen == 0)
        {
            byte[] copy = GC.AllocateUninitializedArray<byte>(primaryNalus.Length);
            primaryNalus.CopyTo(copy);
            return copy;
        }

        if ((long)prefixLen + primaryNalus.Length > int.MaxValue)
            throw new InvalidOperationException("HEVC hev1 payload exceeds maximum supported size.");

        byte[] combined = GC.AllocateUninitializedArray<byte>(prefixLen + primaryNalus.Length);
        int written = WriteInBandParameterSets(hvcC, combined);
        primaryNalus.CopyTo(combined.AsSpan(written));
        return combined;
    }

    private static int MeasureInBandParameterSetBytes(ReadOnlySpan<byte> hvcC)
    {
        if (hvcC.Length < 23 || hvcC[0] != 1)
            return 0;

        int arrays = hvcC[22];
        int pos = 23;
        int total = 0;

        for (int a = 0; a < arrays; a++)
        {
            if (3 > hvcC.Length - pos)
                return 0;

            int nalType = hvcC[pos] & 0x3F;
            int count = BinaryPrimitives.ReadUInt16BigEndian(hvcC.Slice(pos + 1, 2));
            pos += 3;
            bool include = nalType is HevcCoreBitStream.NalVps or HevcCoreBitStream.NalSps or HevcCoreBitStream.NalPps;

            for (int i = 0; i < count; i++)
            {
                if (2 > hvcC.Length - pos)
                    return 0;

                int len = BinaryPrimitives.ReadUInt16BigEndian(hvcC.Slice(pos, 2));
                pos += 2;
                if (len < 2 || len > hvcC.Length - pos)
                    return 0;

                if (include)
                    total += 4 + len;
                pos += len;
            }
        }

        return total;
    }

    private static int WriteInBandParameterSets(ReadOnlySpan<byte> hvcC, Span<byte> destination)
    {
        int arrays = hvcC[22];
        int pos = 23;
        int dstPos = 0;

        for (int a = 0; a < arrays; a++)
        {
            int nalType = hvcC[pos] & 0x3F;
            int count = BinaryPrimitives.ReadUInt16BigEndian(hvcC.Slice(pos + 1, 2));
            pos += 3;
            bool include = nalType is HevcCoreBitStream.NalVps or HevcCoreBitStream.NalSps or HevcCoreBitStream.NalPps;

            for (int i = 0; i < count; i++)
            {
                int len = BinaryPrimitives.ReadUInt16BigEndian(hvcC.Slice(pos, 2));
                pos += 2;
                if (include)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(dstPos, 4), (uint)len);
                    hvcC.Slice(pos, len).CopyTo(destination.Slice(dstPos + 4, len));
                    dstPos += 4 + len;
                }
                pos += len;
            }
        }

        return dstPos;
    }

    private static bool TryGetBytesPerPixel(PixelFormat format, out int bytesPerPixel)
    {
        switch (format)
        {
            case PixelFormat.Rgba8888:
            case PixelFormat.Bgra8888:
                bytesPerPixel = 4;
                return true;
            case PixelFormat.Bgr888:
            case PixelFormat.Rgb888:
                bytesPerPixel = 3;
                return true;
            case PixelFormat.Gray8:
                bytesPerPixel = 1;
                return true;
            default:
                bytesPerPixel = 0;
                return false;
        }
    }
}

/// <summary>建立純託管 <see cref="HevcVideoFrameEncoder"/> 之工廠實作（分別註冊 <c>hvc1</c> 與 <c>hev1</c>）。</summary>
public sealed class HevcVideoFrameEncoderFactory : IVideoFrameEncoderFactory
{
    /// <summary>輸出 <c>hvc1</c> 之全域單例工廠實例。</summary>
    public static HevcVideoFrameEncoderFactory Hvc1Instance { get; } = new("hvc1");

    /// <summary>輸出 <c>hev1</c> 之全域單例工廠實例。</summary>
    public static HevcVideoFrameEncoderFactory Hev1Instance { get; } = new("hev1");

    private HevcVideoFrameEncoderFactory(string codecFourCc)
    {
        CodecFourCc = codecFourCc;
    }

    /// <summary>支援之 FourCC（<c>hvc1</c> 或 <c>hev1</c>）。</summary>
    public string CodecFourCc { get; }

    /// <summary>純託管軟體實作，固定回傳 <see langword="false"/>。</summary>
    public bool IsHardwareAccelerated => false;

    /// <summary>建立新的未組態 <see cref="HevcVideoFrameEncoder"/> 實例。</summary>
    public IVideoFrameEncoder CreateEncoder() => new HevcVideoFrameEncoder(CodecFourCc);
}
