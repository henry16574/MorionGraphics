using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Imaging;

/// <summary>
/// 輔助雙軌視訊（AVIS / MP4 Alpha）將單色／亮度解碼幀以零穩態配置寫入目標 <see cref="RgbaImage"/> 之 Alpha 通道。
/// </summary>
public static class VideoAlphaPlaneHelper
{
    [ThreadStatic]
    private static byte[]? t_scratch;

    [ThreadStatic]
    private static bool t_inUse;

    /// <summary>
    /// 透過 <paramref name="decoder"/> 之 <see cref="IVideoTrackDecoder.TryDecodeFramePixmapInto"/> 解碼輔助封包並散佈至 <paramref name="target"/> Alpha 通道。
    /// </summary>
    public static bool TryDecodeAlphaViaPixmapInto(
        IVideoTrackDecoder decoder,
        ReadOnlySpan<byte> packetBytes,
        RgbaImage target,
        bool fullRange = true)
    {
        if (decoder is null || target is null || packetBytes.IsEmpty)
            return false;

        int width = target.Width;
        int height = target.Height;
        if (width <= 0 || height <= 0)
            return false;

        long pxLong = (long)width * height;
        if (pxLong > int.MaxValue / 4 || target.RgbaPixels.Length < pxLong * 4)
            return false;

        int pixelCount = (int)pxLong;
        int rgbaBytes = pixelCount * 4;
        bool leasedTls = !t_inUse;
        byte[]? buf = null;
        bool fromPool = false;

        if (leasedTls)
        {
            t_inUse = true;
            buf = t_scratch;
            if (buf is null || buf.Length < rgbaBytes)
            {
                if (rgbaBytes <= 2 * 1024 * 1024)
                {
                    buf = GC.AllocateUninitializedArray<byte>(rgbaBytes);
                    t_scratch = buf;
                }
                else
                {
                    buf = ArrayPool<byte>.Shared.Rent(rgbaBytes);
                    fromPool = true;
                }
            }
        }
        else
        {
            buf = ArrayPool<byte>.Shared.Rent(rgbaBytes);
            fromPool = true;
        }

        try
        {
            Span<byte> dstRgba = target.RgbaPixels.AsSpan(0, rgbaBytes);
            Span<byte> graySpan = buf.AsSpan(0, pixelCount);
            if (decoder.TryDecodeFramePixmapInto(packetBytes, graySpan, PixelFormat.Gray8, width, out PixmapInfo gInfo)
                && gInfo.Width == width && gInfo.Height == height)
            {
                ScatterAlpha(graySpan, strideBytesPerPixel: 1, dstRgba, pixelCount, fullRange);
                return true;
            }

            Span<byte> rgbaSpan = buf.AsSpan(0, rgbaBytes);
            if (decoder.TryDecodeFramePixmapInto(packetBytes, rgbaSpan, PixelFormat.Rgba8888, width * 4, out PixmapInfo rInfo)
                && rInfo.Width == width && rInfo.Height == height)
            {
                ScatterAlpha(rgbaSpan, strideBytesPerPixel: 4, dstRgba, pixelCount, fullRange);
                return true;
            }

            return false;
        }
        finally
        {
            if (fromPool)
                ArrayPool<byte>.Shared.Return(buf, clearArray: false);
            if (leasedTls)
                t_inUse = false;
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void ScatterAlpha(ReadOnlySpan<byte> lumaSource, int strideBytesPerPixel, Span<byte> targetRgba, int pixelCount, bool fullRange)
    {
        if (pixelCount <= 0 || strideBytesPerPixel <= 0) return;
        int i = 0;
        if (BitConverter.IsLittleEndian && (strideBytesPerPixel == 1 || strideBytesPerPixel == 4))
        {
            ref byte srcB = ref MemoryMarshal.GetReference(lumaSource);
            ref uint dstU = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(targetRgba));
            ref uint srcU = ref Unsafe.As<byte, uint>(ref srcB);
            if (Avx512F.IsSupported)
            {
                Vector512<uint> mRgb = Vector512.Create(0x00FF_FFFFu), mLo = Vector512.Create(0xFFu), v16 = Vector512.Create(16u), v219 = Vector512.Create(219u), vM = Vector512.Create(152618u), vB = Vector512.Create(65255u);
                for (; i <= pixelCount - 16; i += 16)
                {
                    Vector512<uint> a = strideBytesPerPixel == 1 ? Avx512F.ConvertToVector512Int32(Vector128.LoadUnsafe(ref srcB, (nuint)i)).AsUInt32() : (Vector512.LoadUnsafe(ref srcU, (nuint)i) & mLo);
                    if (!fullRange) { Vector512<uint> y = Vector512.Min(Vector512.Max(a, v16) - v16, v219); a = ((y * vM) + vB) >> 17; }
                    ((Vector512.LoadUnsafe(ref dstU, (nuint)i) & mRgb) | (a << 24)).StoreUnsafe(ref dstU, (nuint)i);
                }
            }
            if (Avx2.IsSupported)
            {
                Vector256<uint> mRgb = Vector256.Create(0x00FF_FFFFu), mLo = Vector256.Create(0xFFu), v16 = Vector256.Create(16u), v219 = Vector256.Create(219u), vM = Vector256.Create(152618u), vB = Vector256.Create(65255u);
                for (; i <= pixelCount - 8; i += 8)
                {
                    Vector256<uint> a = strideBytesPerPixel == 1 ? Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcB, (nuint)i))).AsByte()).AsUInt32() : (Vector256.LoadUnsafe(ref srcU, (nuint)i) & mLo);
                    if (!fullRange) { Vector256<uint> y = Vector256.Min(Vector256.Max(a, v16) - v16, v219); a = ((y * vM) + vB) >> 17; }
                    ((Vector256.LoadUnsafe(ref dstU, (nuint)i) & mRgb) | (a << 24)).StoreUnsafe(ref dstU, (nuint)i);
                }
            }
            if (!Avx512F.IsSupported && !Avx2.IsSupported && Vector128.IsHardwareAccelerated)
            {
                Vector128<uint> mRgb = Vector128.Create(0x00FF_FFFFu), mLo = Vector128.Create(0xFFu), v16 = Vector128.Create(16u), v219 = Vector128.Create(219u), vM = Vector128.Create(152618u), vB = Vector128.Create(65255u);
                for (; i <= pixelCount - 4; i += 4)
                {
                    Vector128<uint> a = strideBytesPerPixel == 1 ? Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcB, (nuint)i))).AsByte())) : (Vector128.LoadUnsafe(ref srcU, (nuint)i) & mLo);
                    if (!fullRange) { Vector128<uint> y = Vector128.Min(Vector128.Max(a, v16) - v16, v219); a = ((y * vM) + vB) >> 17; }
                    ((Vector128.LoadUnsafe(ref dstU, (nuint)i) & mRgb) | (a << 24)).StoreUnsafe(ref dstU, (nuint)i);
                }
            }
        }
        if (fullRange) { for (; i < pixelCount; i++) targetRgba[(i * 4) + 3] = lumaSource[i * strideBytesPerPixel]; }
        else { for (; i < pixelCount; i++) { uint y = (uint)Math.Clamp(lumaSource[i * strideBytesPerPixel] - 16, 0, 219); targetRgba[(i * 4) + 3] = (byte)(((y * 152618u) + 65255u) >> 17); } }
    }
}
