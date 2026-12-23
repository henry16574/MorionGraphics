using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware;

public interface IHardwareImageCodec
{
    string BackendName { get; }
    bool IsAvailable { get; }

    bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error);

    bool TryDecodeAnimated(
        ReadOnlySpan<byte> encodedBytes,
        in CodecOptions options,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error);

    bool TryEncode(
        RgbaImage image,
        ImageFormat format,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error);
}
