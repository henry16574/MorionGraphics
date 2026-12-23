using System.Buffers;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Surface;

public readonly record struct GraphicsFrameStats(
    string BackendName,
    int OpCount,
    long RenderMicroseconds,
    bool UsedGpu);

/// <summary>可抽換渲染後端介面（CPU Software / Direct3D 11 / Direct3D 12 / Vulkan 共用）。</summary>
public interface IGraphicsBackend : IDisposable
{
    string BackendName { get; }
    int Width { get; }
    int Height { get; }
    GraphicsFrameStats LastStats { get; }

    void Resize(int width, int height);
    void Submit(CommandBuffer buffer);
    bool TryCopyRgba(Span<byte> destination);
    void EncodePng(IBufferWriter<byte> writer);
}

/// <summary>
/// 現代化 2D 繪圖表面門面：持有跨幀重用 <see cref="CommandBuffer"/> 與單幀 <see cref="FrameCanvas"/>，
/// 提供零 LOH 配置之 <see cref="TryCopyRgba"/> 與 <see cref="EncodePng"/>。
/// </summary>
public sealed class GraphicsSurface : IDisposable
{
    private readonly IGraphicsBackend _backend;
    private readonly CommandBuffer _buffer = new();
    private readonly Action<CommandBuffer> _submitAction;
    private bool _disposed;

    public GraphicsSurface(IGraphicsBackend backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _submitAction = _backend.Submit;
    }

    public int Width => _backend.Width;
    public int Height => _backend.Height;
    public string BackendName => _backend.BackendName;
    public GraphicsFrameStats LastStats => _backend.LastStats;

    public static GraphicsSurface CreateSoftware(int width, int height) =>
        new(new SoftwareGraphicsBackend(width, height));

    public static GraphicsSurface CreateHardware(int width, int height)
    {
        if (Hardware.HardwareAcceleration.TryCreateHardwareBackend(width, height, out IGraphicsBackend? hw))
        {
            return new GraphicsSurface(hw);
        }
        throw new InvalidOperationException("No hardware graphics backend is available or hardware rendering is disabled.");
    }

    public static GraphicsSurface Create(int width, int height, bool? useHardware = null)
    {
        bool wantHw = useHardware ?? Hardware.HardwareAcceleration.EnableHardwareRendering;
        if (wantHw)
        {
            try
            {
                if (Hardware.HardwareAcceleration.TryCreateHardwareBackend(width, height, out IGraphicsBackend? hw))
                {
                    return new GraphicsSurface(hw);
                }
            }
            catch
            {
                // 若硬體後端初始化失敗，自動安全回退純軟體光柵化管線
            }
        }
        return CreateSoftware(width, height);
    }

    public void Resize(int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _backend.Resize(width, height);
    }

    public FrameCanvas BeginFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _buffer.Reset();
        return new FrameCanvas(_buffer, _submitAction);
    }

    /// <summary>安全繪圖便捷入口：自動建立 <see cref="FrameCanvas"/>、執行 <paramref name="drawAction"/> 並於結束時提交渲染。</summary>
    public void Draw(Action<FrameCanvas> drawAction)
    {
        ArgumentNullException.ThrowIfNull(drawAction);
        using FrameCanvas canvas = BeginFrame();
        drawAction(canvas);
    }

    /// <summary>將目前表面像素回讀為全新 <see cref="RgbaImage"/> 快照。</summary>
    public RgbaImage Snapshot()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int needed = checked(Width * Height * 4);
        byte[] pixels = new byte[needed];
        if (!_backend.TryCopyRgba(pixels))
        {
            throw new InvalidOperationException("Failed to read back RGBA pixels from backend.");
        }
        return new RgbaImage(Width, Height, pixels, RgbaImage.HasAnyNonOpaqueAlpha(pixels, Width, Height));
    }

    /// <summary>將目前表面編碼為 PNG 位元組陣列。</summary>
    public byte[] ToPngBytes()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var writer = new ArrayBufferWriter<byte>((Width * Height * 2) + 256);
        _backend.EncodePng(writer);
        return writer.WrittenSpan.ToArray();
    }

    /// <summary>將目前表面編碼為 JPEG 位元組陣列。</summary>
    public byte[] ToJpegBytes(int quality = 90)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int needed = checked(Width * Height * 4);
        byte[] rgba = ArrayPool<byte>.Shared.Rent(needed);
        try
        {
            if (!_backend.TryCopyRgba(rgba.AsSpan(0, needed)))
            {
                throw new InvalidOperationException("Failed to read back RGBA pixels from backend.");
            }
            return ImageCodec.EncodeJpeg(rgba.AsSpan(0, needed), Width, Height, quality);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rgba);
        }
    }

    public bool TryCopyRgba(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _backend.TryCopyRgba(destination);
    }

    public void EncodePng(IBufferWriter<byte> writer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _backend.EncodePng(writer);
    }

    public void SavePng(string filePath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var writer = new ArrayBufferWriter<byte>((Width * Height * 2) + 256);
        _backend.EncodePng(writer);
        using var fs = File.Create(filePath);
        fs.Write(writer.WrittenSpan);
    }

    public void SaveJpeg(string filePath, int quality = 90)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        int needed = Width * Height * 4;
        byte[] rgba = ArrayPool<byte>.Shared.Rent(needed);
        try
        {
            if (!_backend.TryCopyRgba(rgba.AsSpan(0, needed)))
            {
                throw new InvalidOperationException("Failed to read back RGBA pixels from backend.");
            }
            byte[] jpeg = ImageCodec.EncodeJpeg(rgba.AsSpan(0, needed), Width, Height, quality);
            File.WriteAllBytes(filePath, jpeg);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rgba);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _buffer.Dispose();
        _backend.Dispose();
    }
}
