using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware;

/// <summary>
/// Windows Imaging Component (WIC) + Direct2D/D3D11 <c>IWICImageEncoder</c> 硬體加速影像編解碼器。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class WicHardwareImageCodec : IHardwareImageCodec, IDisposable
{
    private readonly Lock _sync = new();
    private nint _factory;
    private nint _factory2;
    private nint _d3dDevice;
    private nint _d3dContext;
    private nint _d2dDevice;
    private nint _d2dContext;
    private bool _initAttempted;
    private int _disposedFlag;
    private bool _disposed => Volatile.Read(ref _disposedFlag) != 0;

    public string BackendName => _d2dDevice != 0 ? "Windows.WIC+D2D1.Hardware" : "Windows.WIC";

    public bool IsAvailable
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            EnsureInitialized();
            return _factory != 0;
        }
    }

    private void EnsureInitialized()
    {
        if (_initAttempted || _disposed) return;
        lock (_sync)
        {
            if (_initAttempted || _disposed) return;
            _initAttempted = true;
            if (!OperatingSystem.IsWindows()) return;

            ComNative.EnsureComInitialized();
            int hr = ComNative.CoCreateInstance(
                WicInterop.CLSID_WICImagingFactory2, 0, ComNative.CLSCTX_INPROC_SERVER,
                WicInterop.IID_IWICImagingFactory2, out _factory2);
            if (hr >= 0 && _factory2 != 0)
            {
                _factory = _factory2;
            }
            else
            {
                _factory2 = 0;
                hr = ComNative.CoCreateInstance(
                    WicInterop.CLSID_WICImagingFactory, 0, ComNative.CLSCTX_INPROC_SERVER,
                    WicInterop.IID_IWICImagingFactory, out _factory);
                if (hr < 0) _factory = 0;
            }

            if (_factory2 != 0)
            {
                TryInitGpuDevice();
            }
        }
    }

    private void TryInitGpuDevice()
    {
        int hr = ComNative.D3D11CreateDevice(
            0, D2D1D3D11Interop.D3D_DRIVER_TYPE_HARDWARE, 0,
            D2D1D3D11Interop.D3D11_CREATE_DEVICE_BGRA_SUPPORT, null, 0,
            D2D1D3D11Interop.D3D11_SDK_VERSION, out _d3dDevice, out _, out _d3dContext);
        if (hr < 0 || _d3dDevice == 0) return;

        nint d2dFactory = 0, dxgiDev = 0;
        try
        {
            if (ComNative.D2D1CreateFactory(D2D1D3D11Interop.D2D1_FACTORY_TYPE_MULTI_THREADED, D2D1D3D11Interop.IID_ID2D1Factory1, 0, out d2dFactory) < 0)
                return;
            if (ComNative.ComQueryInterface(_d3dDevice, D2D1D3D11Interop.IID_IDXGIDevice, out dxgiDev) < 0)
                return;
            if (D2D1D3D11Interop.Factory1CreateDevice(d2dFactory, dxgiDev, out _d2dDevice) < 0)
                return;
            _ = D2D1D3D11Interop.DeviceCreateDeviceContext(_d2dDevice, 0, out _d2dContext);
        }
        finally
        {
            ComNative.ComRelease(dxgiDev);
            ComNative.ComRelease(d2dFactory);
        }
    }

    public bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        image = null;
        error = null;
        if (!IsAvailable || encodedBytes.IsEmpty)
        {
            error = "WIC_UNAVAILABLE";
            return false;
        }

        lock (_sync)
        {
            if (_disposed || _factory == 0)
            {
                error = "WIC_UNAVAILABLE";
                return false;
            }
            ComNative.EnsureComInitialized();

            // 若為動態/多幀請求首幀或單幀解碼，使用 WIC Decoder
            nint stream = 0, decoder = 0, frame = 0;
            try
            {
                if (WicInterop.CreateStream(_factory, out stream) < 0)
                {
                    error = "WIC_STREAM_CREATE_FAILED";
                    return false;
                }

                fixed (byte* pData = encodedBytes)
                {
                    if (WicInterop.StreamInitializeFromMemory(stream, pData, (uint)encodedBytes.Length) < 0)
                    {
                        error = "WIC_STREAM_INIT_FAILED";
                        return false;
                    }

                    if (WicInterop.CreateDecoderFromStream(_factory, stream, 0, WicInterop.WICDecodeMetadataCacheOnDemand, out decoder) < 0)
                    {
                        error = "WIC_DECODE_FAILED";
                        return false;
                    }

                    if (WicInterop.DecoderGetFrame(decoder, 0, out frame) < 0)
                    {
                        error = "WIC_FRAME_FAILED";
                        return false;
                    }

                    return ExtractFrameRgba(frame, in options, out image, out error);
                }
            }
            finally
            {
                ComNative.ComRelease(frame);
                ComNative.ComRelease(decoder);
                ComNative.ComRelease(stream);
            }
        }
    }

    public bool TryDecodeAnimated(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error)
    {
        animated = null;
        error = null;
        if (!IsAvailable || encodedBytes.IsEmpty)
        {
            error = "WIC_UNAVAILABLE";
            return false;
        }

        lock (_sync)
        {
            if (_disposed || _factory == 0)
            {
                error = "WIC_UNAVAILABLE";
                return false;
            }
            ComNative.EnsureComInitialized();

            nint stream = 0, decoder = 0;
            try
            {
                if (WicInterop.CreateStream(_factory, out stream) < 0) return false;
                fixed (byte* pData = encodedBytes)
                {
                    if (WicInterop.StreamInitializeFromMemory(stream, pData, (uint)encodedBytes.Length) < 0) return false;
                    if (WicInterop.CreateDecoderFromStream(_factory, stream, 0, WicInterop.WICDecodeMetadataCacheOnDemand, out decoder) < 0)
                    {
                        error = "WIC_DECODE_FAILED";
                        return false;
                    }

                    if (WicInterop.DecoderGetFrameCount(decoder, out uint frameCount) < 0 || frameCount == 0)
                    {
                        error = "WIC_NO_FRAMES";
                        return false;
                    }

                    // Windows WIC 常將多幀 avis 僅視為單張靜態預覽圖；若偵測到容器具多幀軌道則誠實回傳 false 交由軟體解碼器接手。
                    if (frameCount <= 1 &&
                        ImageCodec.DetectFormat(encodedBytes) == ImageFormat.Avif &&
                        Imaging.NextGen.IsoBmffTrackParser.IsAnimatedBrandOrMultiFrame(encodedBytes, out _, out _, out int seqFrames) &&
                        seqFrames > 1)
                    {
                        error = "WIC_AVIS_SINGLE_FRAME_ONLY";
                        return false;
                    }

                    // 多幀 GIF / WebP 交由純託管解碼器以保留每幀延遲時間、處置方式與畫布偏移合成。
                    if (frameCount > 1)
                    {
                        error = "WIC_ANIMATED_FALLBACK_TO_MANAGED";
                        return false;
                    }

                    var list = new List<ImageFrame>((int)frameCount);
                    int w = 0, h = 0;
                    for (uint i = 0; i < frameCount; i++)
                    {
                        nint frame = 0;
                        try
                        {
                            if (WicInterop.DecoderGetFrame(decoder, i, out frame) < 0) continue;
                            if (ExtractFrameRgba(frame, in options, out RgbaImage? img, out _))
                            {
                                if (i == 0) { w = img.Width; h = img.Height; }
                                list.Add(new ImageFrame(img, 0));
                            }
                        }
                        finally
                        {
                            ComNative.ComRelease(frame);
                        }
                    }

                    if (list.Count == 0) return false;
                    animated = new AnimatedImage(w, h, 0, list);
                    return true;
                }
            }
            finally
            {
                ComNative.ComRelease(decoder);
                ComNative.ComRelease(stream);
            }
        }
    }

    public bool TryEncode(
        RgbaImage image,
        ImageFormat format,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        encoded = null;
        error = null;
        if (!IsAvailable) { error = "WIC_UNAVAILABLE"; return false; }

        Guid container = format switch
        {
            ImageFormat.Png => WicInterop.GUID_ContainerFormatPng,
            ImageFormat.Jpeg => WicInterop.GUID_ContainerFormatJpeg,
            ImageFormat.Bmp => WicInterop.GUID_ContainerFormatBmp,
            ImageFormat.Gif => WicInterop.GUID_ContainerFormatGif,
            _ => Guid.Empty
        };
        if (container == Guid.Empty)
        {
            error = $"WIC_UNSUPPORTED_ENCODE_FORMAT: {format}";
            return false;
        }

        lock (_sync)
        {
            if (_disposed || _factory == 0) { error = "WIC_UNAVAILABLE"; return false; }
            ComNative.EnsureComInitialized();

            nint hStream = 0, encoder = 0, frame = 0, propBag = 0;
            try
            {
                if (ComNative.CreateStreamOnHGlobal(0, 1, out hStream) < 0) { error = "STREAM_CREATE_FAILED"; return false; }
                if (WicInterop.CreateEncoder(_factory, container, 0, out encoder) < 0) { error = "WIC_ENCODER_CREATE_FAILED"; return false; }
                if (WicInterop.EncoderInitialize(encoder, hStream, 2 /* WICBitmapEncoderNoCache */) < 0) { error = "WIC_ENCODER_INIT_FAILED"; return false; }
                if (WicInterop.EncoderCreateNewFrame(encoder, out frame, out propBag) < 0) { error = "WIC_FRAME_CREATE_FAILED"; return false; }

                if (format == ImageFormat.Jpeg && propBag != 0)
                {
                    float q = Math.Clamp(options.Quality, 1, 100) / 100f;
                    _ = WicInterop.PropBagWriteFloat(propBag, "ImageQuality", q);
                }

                if (WicInterop.FrameEncodeInitialize(frame, propBag) < 0) { error = "WIC_FRAME_INIT_FAILED"; return false; }

                // 若具 GPU D2D1 裝置且為 PNG/JPEG，優先走 GPU IWICImageEncoder 硬體加速管線
                bool wroteViaGpu = false;
                if (_factory2 != 0 && _d2dDevice != 0 && _d2dContext != 0 && format is ImageFormat.Png or ImageFormat.Jpeg)
                {
                    wroteViaGpu = TryWriteViaImageEncoder(image, frame);
                }

                if (!wroteViaGpu)
                {
                    if (WicInterop.FrameEncodeSetSize(frame, (uint)image.Width, (uint)image.Height) < 0) { error = "WIC_SET_SIZE_FAILED"; return false; }
                    Guid pixFmt = WicInterop.GUID_WICPixelFormat32bppBGRA;
                    if (WicInterop.FrameEncodeSetPixelFormat(frame, ref pixFmt) < 0) { error = "WIC_SET_FMT_FAILED"; return false; }

                    int pixelCount = checked(image.Width * image.Height);
                    if (pixFmt == WicInterop.GUID_WICPixelFormat32bppBGRA)
                    {
                        int pixelBytes = checked(pixelCount * 4);
                        byte[] bgra = ArrayPool<byte>.Shared.Rent(pixelBytes);
                        try
                        {
                            ConvertRgbaToBgra(image.RgbaPixels, pixelBytes, bgra);
                            uint stride = (uint)(image.Width * 4);
                            fixed (byte* pBgra = bgra)
                            {
                                if (WicInterop.FrameEncodeWritePixels(frame, (uint)image.Height, stride, (uint)pixelBytes, pBgra) < 0)
                                {
                                    error = "WIC_WRITE_PIXELS_FAILED";
                                    return false;
                                }
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(bgra);
                        }
                    }
                    else if (pixFmt == WicInterop.GUID_WICPixelFormat24bppBGR)
                    {
                        int stride24 = checked(((image.Width * 3) + 3) & ~3);
                        int bufBytes = checked(stride24 * image.Height);
                        byte[] bgr = ArrayPool<byte>.Shared.Rent(bufBytes);
                        try
                        {
                            ReadOnlySpan<byte> src = image.RgbaPixels;
                            for (int y = 0; y < image.Height; y++)
                            {
                                int sRow = y * image.Width * 4;
                                int dRow = y * stride24;
                                for (int x = 0; x < image.Width; x++)
                                {
                                    int si = sRow + (x * 4);
                                    int di = dRow + (x * 3);
                                    bgr[di] = src[si + 2];
                                    bgr[di + 1] = src[si + 1];
                                    bgr[di + 2] = src[si];
                                }
                            }
                            fixed (byte* pBgr = bgr)
                            {
                                if (WicInterop.FrameEncodeWritePixels(frame, (uint)image.Height, (uint)stride24, (uint)bufBytes, pBgr) < 0)
                                {
                                    error = "WIC_WRITE_PIXELS_FAILED";
                                    return false;
                                }
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(bgr);
                        }
                    }
                    else
                    {
                        error = $"WIC_NEGOTIATED_FORMAT_UNSUPPORTED: {pixFmt}";
                        return false;
                    }
                }

                if (WicInterop.FrameEncodeCommit(frame) < 0 || WicInterop.EncoderCommit(encoder) < 0)
                {
                    error = "WIC_COMMIT_FAILED";
                    return false;
                }

                if (ComNative.GetHGlobalFromStream(hStream, out nint hMem) < 0 || hMem == 0)
                {
                    error = "WIC_HGLOBAL_FAILED";
                    return false;
                }

                ulong exactSize = 0;
                int seekHr = ComNative.StreamSeek(hStream, 0, 2 /* STREAM_SEEK_END */, out exactSize);
                nuint size = seekHr >= 0 && exactSize > 0 && exactSize <= int.MaxValue
                    ? (nuint)exactSize
                    : ComNative.GlobalSize(hMem);
                nint pMem = ComNative.GlobalLock(hMem);
                if (pMem == 0 || size == 0 || size > int.MaxValue) { error = "WIC_LOCK_FAILED"; return false; }
                try
                {
                    encoded = new byte[(int)size];
                    Marshal.Copy(pMem, encoded, 0, (int)size);
                    return true;
                }
                finally
                {
                    _ = ComNative.GlobalUnlock(hMem);
                }
            }
            finally
            {
                ComNative.ComRelease(propBag);
                ComNative.ComRelease(frame);
                ComNative.ComRelease(encoder);
                ComNative.ComRelease(hStream);
            }
        }
    }

    private bool TryWriteViaImageEncoder(RgbaImage image, nint frameEncode)
    {
        nint imgEncoder = 0, d2dBmp = 0;
        try
        {
            lock (_sync)
            {
                if (_disposed || _factory2 == 0 || _d2dDevice == 0 || _d2dContext == 0)
                    return false;
                if (WicInterop.CreateImageEncoder(_factory2, _d2dDevice, out imgEncoder) < 0 || imgEncoder == 0)
                    return false;

                int pixelBytes = image.Width * image.Height * 4;
                byte[] pRgba = ArrayPool<byte>.Shared.Rent(pixelBytes);
                try
                {
                    ConvertRgbaToPremultiplied(image.RgbaPixels, pixelBytes, pRgba);
                    var props = new D2D1D3D11Interop.D2D1_BITMAP_PROPERTIES1(
                        new D2D1D3D11Interop.D2D1_PIXEL_FORMAT(D2D1D3D11Interop.DXGI_FORMAT_R8G8B8A8_UNORM, D2D1D3D11Interop.D2D1_ALPHA_MODE_PREMULTIPLIED),
                        96f, 96f, D2D1D3D11Interop.D2D1_BITMAP_OPTIONS_NONE, 0);

                    fixed (byte* pSrc = pRgba)
                    {
                        if (D2D1D3D11Interop.DcCreateBitmap(_d2dContext, new D2D1D3D11Interop.D2D1_SIZE_U((uint)image.Width, (uint)image.Height),
                            (nint)pSrc, (uint)(image.Width * 4), in props, out d2dBmp) < 0 || d2dBmp == 0)
                            return false;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(pRgba);
                }

                return WicInterop.ImageEncoderWriteFrame(imgEncoder, d2dBmp, frameEncode, 0) >= 0;
            }
        }
        finally
        {
            ComNative.ComRelease(d2dBmp);
            ComNative.ComRelease(imgEncoder);
        }
    }

    private bool ExtractFrameRgba(nint frame, in CodecOptions options, [NotNullWhen(true)] out RgbaImage? image, out string? error)
    {
        image = null;
        error = null;
        nint currentSource = frame;
        nint clipper = 0, scaler = 0, converter = 0;
        try
        {
            if (WicInterop.SourceGetSize(currentSource, out uint w, out uint h) < 0 || w == 0 || h == 0)
            {
                error = "WIC_GET_SIZE_FAILED";
                return false;
            }

            if (options.Subset.HasValue)
            {
                RectI sub = options.Subset.Value.Intersect(new RectI(0, 0, (int)w, (int)h));
                if (sub.IsEmpty) { error = "SUBSET_EMPTY"; return false; }
                if (WicInterop.CreateBitmapClipper(_factory, out clipper) >= 0 &&
                    WicInterop.ClipperInitialize(clipper, currentSource, new WicInterop.WICRect { X = sub.X, Y = sub.Y, Width = sub.Width, Height = sub.Height }) >= 0)
                {
                    currentSource = clipper;
                    w = (uint)sub.Width;
                    h = (uint)sub.Height;
                }
            }

            if (options.TargetSize.HasValue && options.TargetSize.Value.X > 0 && options.TargetSize.Value.Y > 0 &&
                (options.TargetSize.Value.X != (int)w || options.TargetSize.Value.Y != (int)h))
            {
                uint tw = (uint)options.TargetSize.Value.X, th = (uint)options.TargetSize.Value.Y;
                if (WicInterop.CreateBitmapScaler(_factory, out scaler) >= 0 &&
                    WicInterop.ScalerInitialize(scaler, currentSource, tw, th, WicInterop.WICBitmapInterpolationModeHighQualityCubic) >= 0)
                {
                    currentSource = scaler;
                    w = tw;
                    h = th;
                }
            }

            if (WicInterop.CreateFormatConverter(_factory, out converter) < 0 ||
                WicInterop.ConverterInitialize(converter, currentSource, WicInterop.GUID_WICPixelFormat32bppRGBA, 0, 0, 0.0, 0) < 0)
            {
                error = "WIC_FORMAT_CONVERT_FAILED";
                return false;
            }

            uint stride = w * 4;
            byte[] rgba = new byte[(int)(stride * h)];
            fixed (byte* pDst = rgba)
            {
                if (WicInterop.SourceCopyPixels(converter, null, stride, (uint)rgba.Length, pDst) < 0)
                {
                    error = "WIC_COPY_PIXELS_FAILED";
                    return false;
                }
            }

            image = new RgbaImage((int)w, (int)h, rgba, RgbaImage.HasAnyNonOpaqueAlpha(rgba, (int)w, (int)h));
            return true;
        }
        finally
        {
            ComNative.ComRelease(converter);
            ComNative.ComRelease(scaler);
            ComNative.ComRelease(clipper);
        }
    }

    private static void ConvertRgbaToBgra(byte[] rgba, int byteLen, byte[] bgra)
    {
        int pixels = byteLen >> 2;
        fixed (byte* pSrc = rgba, pDst = bgra)
        {
            uint* src = (uint*)pSrc;
            uint* dst = (uint*)pDst;
            for (int i = 0; i < pixels; i++)
            {
                uint px = src[i];
                dst[i] = (px & 0xFF00FF00u) | ((px & 0x00FF0000u) >> 16) | ((px & 0x000000FFu) << 16);
            }
        }
    }

    private static void ConvertRgbaToPremultiplied(byte[] rgba, int byteLen, byte[] prgba)
    {
        int pixels = byteLen >> 2;
        fixed (byte* pSrc = rgba, pDst = prgba)
        {
            uint* src = (uint*)pSrc;
            uint* dst = (uint*)pDst;
            for (int i = 0; i < pixels; i++)
            {
                uint px = src[i];
                uint a = px >> 24;
                if (a == 255u)
                {
                    dst[i] = px;
                }
                else if (a == 0u)
                {
                    dst[i] = 0u;
                }
                else
                {
                    uint r = px & 0xFFu;
                    uint g = (px >> 8) & 0xFFu;
                    uint b = (px >> 16) & 0xFFu;
                    uint pr = (((r * a) + 128u) + (((r * a) + 128u) >> 8)) >> 8;
                    uint pg = (((g * a) + 128u) + (((g * a) + 128u) >> 8)) >> 8;
                    uint pb = (((b * a) + 128u) + (((b * a) + 128u) >> 8)) >> 8;
                    dst[i] = pr | (pg << 8) | (pb << 16) | (a << 24);
                }
            }
        }
    }

    ~WicHardwareImageCodec() => Dispose(disposing: false);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;

        if (disposing)
        {
            lock (_sync)
            {
                ReleaseComHandles();
            }
        }
        else
        {
            try
            {
                ReleaseComHandles();
            }
            catch
            {
                // Finalizer 路徑禁止拋出例外，避免終止行程。
            }
        }
    }

    private void ReleaseComHandles()
    {
        nint d2dContext = Interlocked.Exchange(ref _d2dContext, 0);
        nint d2dDevice = Interlocked.Exchange(ref _d2dDevice, 0);
        nint d3dContext = Interlocked.Exchange(ref _d3dContext, 0);
        nint d3dDevice = Interlocked.Exchange(ref _d3dDevice, 0);
        nint factory2 = Interlocked.Exchange(ref _factory2, 0);
        nint factory = Interlocked.Exchange(ref _factory, 0);

        ComNative.ComRelease(d2dContext);
        ComNative.ComRelease(d2dDevice);
        ComNative.ComRelease(d3dContext);
        ComNative.ComRelease(d3dDevice);
        if (factory2 != 0 && factory2 != factory) ComNative.ComRelease(factory2);
        ComNative.ComRelease(factory);
    }
}
