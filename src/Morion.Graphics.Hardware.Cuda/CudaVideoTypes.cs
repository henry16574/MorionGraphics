using System.Runtime.InteropServices;

namespace Morion.Graphics.Hardware.Cuda;

/// <summary>NVIDIA 硬體視訊編解碼標準。</summary>
public enum CudaHardwareVideoCodec : byte
{
    /// <summary>H.264 / AVC。</summary>
    H264 = 0,
    /// <summary>H.265 / HEVC。</summary>
    Hevc = 1,
    /// <summary>AV1（解碼）。</summary>
    Av1 = 2,
    /// <summary>VP9（解碼）。</summary>
    Vp9 = 3
}

/// <summary>NV12 與 RGB/BGR 互轉之色彩矩陣與範圍。</summary>
public enum CudaHardwareColorMatrix : byte
{
    /// <summary>ITU-R BT.601 有限範圍（Y: 16..235, UV: 16..240）。</summary>
    Bt601Limited = 0,
    /// <summary>ITU-R BT.709 有限範圍（Y: 16..235, UV: 16..240）。</summary>
    Bt709Limited = 1,
    /// <summary>ITU-R BT.601 全範圍（0..255）。</summary>
    Bt601Full = 2,
    /// <summary>ITU-R BT.709 全範圍（0..255）。</summary>
    Bt709Full = 3
}

/// <summary>GPU 視訊影格像素配置（8-bit 交錯 BGR / RGBA）。</summary>
public enum CudaHardwarePixelFormat : byte
{
    /// <summary>3 通道 B,G,R。</summary>
    Bgr24 = 0,
    /// <summary>4 通道 R,G,B,A。</summary>
    Rgba32 = 1
}

/// <summary>共享色彩轉換選項與對齊工具。</summary>
internal static class CudaCodecColorHelper
{
    internal static uint AlignPitch(int width, int alignment)
    {
        if (width <= 0 || alignment <= 0 || (alignment & (alignment - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(width), $"Invalid width ({width}) or alignment ({alignment}).");
        long mask = alignment - 1L;
        long aligned = checked((width + mask) & ~mask);
        if (aligned <= 0 || aligned > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(width), $"Aligned pitch overflows uint32: {aligned}.");
        return (uint)aligned;
    }

    internal static void ValidateColorMatrix(CudaHardwareColorMatrix matrix, string paramName)
    {
        if ((uint)matrix > (uint)CudaHardwareColorMatrix.Bt709Full)
            throw new ArgumentOutOfRangeException(paramName, matrix, "Unsupported CudaHardwareColorMatrix value.");
    }

    internal static void GetVuiColorParams(
        CudaHardwareColorMatrix matrix,
        out uint videoFullRange,
        out uint primaries,
        out uint transfer,
        out uint matrixCoeffs)
    {
        videoFullRange = matrix is CudaHardwareColorMatrix.Bt601Full or CudaHardwareColorMatrix.Bt709Full ? 1u : 0u;
        if (matrix is CudaHardwareColorMatrix.Bt709Limited or CudaHardwareColorMatrix.Bt709Full)
        {
            primaries = 1u;
            transfer = 1u;
            matrixCoeffs = 1u;
        }
        else
        {
            primaries = 6u;
            transfer = 6u;
            matrixCoeffs = 6u;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct DisplayRect(short left, short top, short right, short bottom)
    {
        public readonly short Left = left;
        public readonly short Top = top;
        public readonly short Right = right;
        public readonly short Bottom = bottom;
    }
}
