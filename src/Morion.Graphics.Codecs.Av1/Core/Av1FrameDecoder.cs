using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 純 OBU 串流解碼便捷門面（完全與容器解耦；單幀呼叫內部委派至 <see cref="Av1DecoderSession"/>）。
/// </summary>
internal static class Av1FrameDecoder
{
    /// <summary>解碼裸 AV1 OBU 位元串（可含 <c>OBU_SEQUENCE_HEADER</c> + <c>OBU_FRAME</c> 或分離式 <c>FRAME_HEADER</c> + <c>TILE_GROUP</c>）。</summary>
    public static bool TryDecodeObuStream(
        ReadOnlySpan<byte> obuBytes,
        out RgbaImage image,
        bool allowParallel = true,
        ReadOnlySpan<byte> configObus = default)
    {
        image = null!;
        using var session = new Av1DecoderSession { AllowParallelTiles = allowParallel };
        if (!session.TryDecodeObuStream(obuBytes, out Av1DecodedFrame? frame, configObus) || frame is null)
            return false;
        using (frame)
        {
            image = frame.ToRgba();
            return true;
        }
    }
}
