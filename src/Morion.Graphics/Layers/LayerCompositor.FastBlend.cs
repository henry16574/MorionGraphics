using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Layers;

public static partial class LayerCompositor
{
    /// <summary>輕量級緩衝區所有權包裝：支援從 <see cref="ArrayPool{T}"/> 借還，亦支援零複製借用既有陣列。</summary>
    internal struct RentedBuffer : IDisposable
    {
        public byte[] Array;
        public int Length;
        private bool _pooled;

        public static RentedBuffer Rent(int length)
        {
            byte[] arr = ArrayPool<byte>.Shared.Rent(length);
            return new RentedBuffer { Array = arr, Length = length, _pooled = true };
        }

        public static RentedBuffer RentCleared(int length)
        {
            byte[] arr = ArrayPool<byte>.Shared.Rent(length);
            System.Array.Clear(arr, 0, length);
            return new RentedBuffer { Array = arr, Length = length, _pooled = true };
        }

        public static RentedBuffer Borrow(byte[] existing, int length) =>
            new() { Array = existing, Length = length, _pooled = false };

        public static RentedBuffer Adopt(byte[] owned, int length) =>
            new() { Array = owned, Length = length, _pooled = false };

        public void ReplaceWithOwned(byte[] nextOwned, int length)
        {
            if (ReferenceEquals(nextOwned, Array))
            {
                Length = length;
                return;
            }
            Dispose();
            Array = nextOwned;
            Length = length;
            _pooled = false;
        }

        public void Dispose()
        {
            if (_pooled && Array is not null)
            {
                ArrayPool<byte>.Shared.Return(Array);
            }
            Array = null!;
            Length = 0;
            _pooled = false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Div255(int v)
    {
        int t = v + 128;
        return (t + (t >> 8)) >> 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFastIntegerMode(BlendMode mode) =>
        mode is BlendMode.SrcOver or BlendMode.Multiply or BlendMode.Screen
            or BlendMode.Darken or BlendMode.Lighten or BlendMode.Overlay or BlendMode.Plus;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BlendFastRgbChannel(int d, int s, BlendMode mode) => mode switch
    {
        BlendMode.SrcOver => s,
        BlendMode.Multiply => Div255(d * s),
        BlendMode.Screen => d + s - Div255(d * s),
        BlendMode.Darken => d < s ? d : s,
        BlendMode.Lighten => d > s ? d : s,
        BlendMode.Overlay => d <= 127
            ? Div255(2 * d * s)
            : 255 - Div255(2 * (255 - d) * (255 - s)),
        _ => s
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendSrcOverInteger(ref byte dstRef, int bi, int sr, int sg, int sb, int sa)
    {
        if (sa == 255)
        {
            Unsafe.Add(ref dstRef, bi) = (byte)sr;
            Unsafe.Add(ref dstRef, bi + 1) = (byte)sg;
            Unsafe.Add(ref dstRef, bi + 2) = (byte)sb;
            Unsafe.Add(ref dstRef, bi + 3) = 255;
            return;
        }

        int da = Unsafe.Add(ref dstRef, bi + 3);
        if (da == 255)
        {
            int inv = 255 - sa;
            Unsafe.Add(ref dstRef, bi) = (byte)Div255((sr * sa) + (Unsafe.Add(ref dstRef, bi) * inv));
            Unsafe.Add(ref dstRef, bi + 1) = (byte)Div255((sg * sa) + (Unsafe.Add(ref dstRef, bi + 1) * inv));
            Unsafe.Add(ref dstRef, bi + 2) = (byte)Div255((sb * sa) + (Unsafe.Add(ref dstRef, bi + 2) * inv));
            return;
        }

        if (da == 0)
        {
            Unsafe.Add(ref dstRef, bi) = (byte)sr;
            Unsafe.Add(ref dstRef, bi + 1) = (byte)sg;
            Unsafe.Add(ref dstRef, bi + 2) = (byte)sb;
            Unsafe.Add(ref dstRef, bi + 3) = (byte)sa;
            return;
        }

        int invA = 255 - sa;
        int outA255 = (sa * 255) + (da * invA);
        int outA = Div255(outA255);
        if (outA == 0)
        {
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, bi), 0u);
            return;
        }
        int half = outA255 >> 1;
        int rSum = (sr * sa * 255) + (Unsafe.Add(ref dstRef, bi) * da * invA);
        int gSum = (sg * sa * 255) + (Unsafe.Add(ref dstRef, bi + 1) * da * invA);
        int bSum = (sb * sa * 255) + (Unsafe.Add(ref dstRef, bi + 2) * da * invA);
        Unsafe.Add(ref dstRef, bi) = (byte)Math.Min(255, (rSum + half) / outA255);
        Unsafe.Add(ref dstRef, bi + 1) = (byte)Math.Min(255, (gSum + half) / outA255);
        Unsafe.Add(ref dstRef, bi + 2) = (byte)Math.Min(255, (bSum + half) / outA255);
        Unsafe.Add(ref dstRef, bi + 3) = (byte)outA;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendOpaqueDstFastMode(ref byte dstRef, int bi, int sr, int sg, int sb, int effA, BlendMode mode)
    {
        int dr = Unsafe.Add(ref dstRef, bi);
        int dg = Unsafe.Add(ref dstRef, bi + 1);
        int db = Unsafe.Add(ref dstRef, bi + 2);

        if (mode == BlendMode.Plus)
        {
            Unsafe.Add(ref dstRef, bi) = (byte)Math.Min(255, dr + Div255(sr * effA));
            Unsafe.Add(ref dstRef, bi + 1) = (byte)Math.Min(255, dg + Div255(sg * effA));
            Unsafe.Add(ref dstRef, bi + 2) = (byte)Math.Min(255, db + Div255(sb * effA));
            return;
        }

        int cr = BlendFastRgbChannel(dr, sr, mode);
        int cg = BlendFastRgbChannel(dg, sg, mode);
        int cb = BlendFastRgbChannel(db, sb, mode);
        int inv = 255 - effA;
        Unsafe.Add(ref dstRef, bi) = (byte)Div255((dr * inv) + (cr * effA));
        Unsafe.Add(ref dstRef, bi + 1) = (byte)Div255((dg * inv) + (cg * effA));
        Unsafe.Add(ref dstRef, bi + 2) = (byte)Div255((db * inv) + (cb * effA));
    }

    private static void FillSolidFast(byte[] dst, int width, RectI roi, Color c)
    {
        int roiW = roi.Right - roi.Left;
        if (roiW <= 0 || roi.Bottom <= roi.Top) return;

        if (BitConverter.IsLittleEndian)
        {
            uint packed = (uint)c.R | ((uint)c.G << 8) | ((uint)c.B << 16) | ((uint)c.A << 24);
            for (int y = roi.Top; y < roi.Bottom; y++)
            {
                int offset = ((y * width) + roi.Left) * 4;
                MemoryMarshal.Cast<byte, uint>(dst.AsSpan(offset, roiW * 4)).Fill(packed);
            }
            return;
        }

        for (int y = roi.Top; y < roi.Bottom; y++)
        {
            int row = y * width;
            for (int x = roi.Left; x < roi.Right; x++)
            {
                int bi = (row + x) * 4;
                dst[bi] = c.R;
                dst[bi + 1] = c.G;
                dst[bi + 2] = c.B;
                dst[bi + 3] = c.A;
            }
        }
    }

    /// <summary>直接將純色圖層混合至目標緩衝區（零中介全畫布緩衝配置）。</summary>
    private static void BlendSolidColor(
        byte[] dst,
        int width,
        RectI roi,
        Color solidColor,
        float opacity,
        BlendMode mode,
        IBlender? blender,
        byte[]? mask,
        int maskStride,
        int maskChannelOffset,
        bool clipToDstAlpha)
    {
        float op = Math.Clamp(opacity, 0f, 1f);
        if (op <= 0f) return;
        if (solidColor.A == 0 && mode == BlendMode.SrcOver) return;

        int baseAlpha = (int)Math.Clamp(MathF.Round(solidColor.A * op), 0f, 255f);
        if (baseAlpha == 0 && mode == BlendMode.SrcOver) return;

        bool canFastInt = blender is null && IsFastIntegerMode(mode);
        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(dst);
        int sr = solidColor.R, sg = solidColor.G, sb = solidColor.B;

        for (int y = roi.Top; y < roi.Bottom; y++)
        {
            int row = y * width;
            for (int x = roi.Left; x < roi.Right; x++)
            {
                int pxIdx = row + x;
                int bi = pxIdx * 4;
                byte dstA = Unsafe.Add(ref dstRef, bi + 3);
                if (clipToDstAlpha && dstA == 0) continue;

                int effA = mask is not null
                    ? Div255(baseAlpha * mask[(pxIdx * maskStride) + maskChannelOffset])
                    : baseAlpha;
                if (effA == 0 && mode == BlendMode.SrcOver) continue;

                if (canFastInt)
                {
                    if (mode == BlendMode.SrcOver && !clipToDstAlpha)
                    {
                        BlendSrcOverInteger(ref dstRef, bi, sr, sg, sb, effA);
                        continue;
                    }
                    if (clipToDstAlpha || dstA == 255)
                    {
                        BlendOpaqueDstFastMode(ref dstRef, bi, sr, sg, sb, effA, mode);
                        continue;
                    }
                }

                float m = mask is not null ? mask[(pxIdx * maskStride) + maskChannelOffset] / 255f : 1f;
                float effAF = (solidColor.A / 255f) * op * m;
                var sc = new ColorF(sr / 255f, sg / 255f, sb / 255f, effAF);
                if (clipToDstAlpha)
                {
                    var dstOpaque = new ColorF(dst[bi] / 255f, dst[bi + 1] / 255f, dst[bi + 2] / 255f, 1f);
                    ColorF res = blender is not null
                        ? blender.Blend(dstOpaque, sc).Clamp01()
                        : PixelBlender.Blend(dstOpaque, sc, mode);
                    dst[bi] = (byte)Math.Clamp(MathF.Round(res.R * 255f), 0f, 255f);
                    dst[bi + 1] = (byte)Math.Clamp(MathF.Round(res.G * 255f), 0f, 255f);
                    dst[bi + 2] = (byte)Math.Clamp(MathF.Round(res.B * 255f), 0f, 255f);
                    dst[bi + 3] = dstA;
                }
                else
                {
                    PixelBlender.BlendRgba8888(dst, bi, sc.ToColor(), mode, blender);
                }
            }
        }
    }

    private static void BlendBuffersFast(
        byte[] dst,
        byte[] src,
        int width,
        RectI roi,
        float opacity,
        BlendMode mode,
        IBlender? blender,
        byte[]? mask,
        int maskStride,
        int maskChannelOffset,
        bool clipToDstAlpha)
    {
        float op = Math.Clamp(opacity, 0f, 1f);
        if (op <= 0f) return;

        int op255 = (int)Math.Clamp(MathF.Round(op * 255f), 0f, 255f);
        if (op255 == 0 && mode == BlendMode.SrcOver) return;

        bool canFastInt = blender is null && IsFastIntegerMode(mode);
        bool fullSrcOver = canFastInt && !clipToDstAlpha && mode == BlendMode.SrcOver && mask is null && op255 == 255;

        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(dst);
        ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(src);

        for (int y = roi.Top; y < roi.Bottom; y++)
        {
            int row = y * width;
            for (int x = roi.Left; x < roi.Right; x++)
            {
                int pxIdx = row + x;
                int bi = pxIdx * 4;
                byte dstA = Unsafe.Add(ref dstRef, bi + 3);
                if (clipToDstAlpha && dstA == 0) continue;

                byte srcA = Unsafe.Add(ref srcRef, bi + 3);
                if (srcA == 0 && mode == BlendMode.SrcOver) continue;

                if (fullSrcOver)
                {
                    if (srcA == 255 && BitConverter.IsLittleEndian)
                    {
                        uint px = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, bi));
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, bi), px);
                    }
                    else
                    {
                        BlendSrcOverInteger(
                            ref dstRef, bi,
                            Unsafe.Add(ref srcRef, bi),
                            Unsafe.Add(ref srcRef, bi + 1),
                            Unsafe.Add(ref srcRef, bi + 2),
                            srcA);
                    }
                    continue;
                }

                if (canFastInt)
                {
                    int effA = op255 == 255 ? srcA : Div255(srcA * op255);
                    if (mask is not null) effA = Div255(effA * mask[(pxIdx * maskStride) + maskChannelOffset]);
                    if (effA == 0 && mode == BlendMode.SrcOver) continue;

                    if (mode == BlendMode.SrcOver && !clipToDstAlpha)
                    {
                        BlendSrcOverInteger(
                            ref dstRef, bi,
                            Unsafe.Add(ref srcRef, bi),
                            Unsafe.Add(ref srcRef, bi + 1),
                            Unsafe.Add(ref srcRef, bi + 2),
                            effA);
                        continue;
                    }
                    if (clipToDstAlpha || dstA == 255)
                    {
                        BlendOpaqueDstFastMode(
                            ref dstRef, bi,
                            Unsafe.Add(ref srcRef, bi),
                            Unsafe.Add(ref srcRef, bi + 1),
                            Unsafe.Add(ref srcRef, bi + 2),
                            effA, mode);
                        continue;
                    }
                }

                float m = mask is not null ? mask[(pxIdx * maskStride) + maskChannelOffset] / 255f : 1f;
                float effAF = (srcA / 255f) * op * m;
                if (effAF <= 0.001f && mode == BlendMode.SrcOver) continue;

                var sc = new ColorF(src[bi] / 255f, src[bi + 1] / 255f, src[bi + 2] / 255f, effAF);
                if (clipToDstAlpha)
                {
                    var dstOpaque = new ColorF(dst[bi] / 255f, dst[bi + 1] / 255f, dst[bi + 2] / 255f, 1f);
                    ColorF res = blender is not null
                        ? blender.Blend(dstOpaque, sc).Clamp01()
                        : PixelBlender.Blend(dstOpaque, sc, mode);
                    dst[bi] = (byte)Math.Clamp(MathF.Round(res.R * 255f), 0f, 255f);
                    dst[bi + 1] = (byte)Math.Clamp(MathF.Round(res.G * 255f), 0f, 255f);
                    dst[bi + 2] = (byte)Math.Clamp(MathF.Round(res.B * 255f), 0f, 255f);
                    dst[bi + 3] = dstA;
                }
                else
                {
                    PixelBlender.BlendRgba8888(dst, bi, sc.ToColor(), mode, blender);
                }
            }
        }
    }
}
