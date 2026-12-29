using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidDropShadowBounds() =>
        throw new ArgumentOutOfRangeException("dst", "DropShadow destination buffer is smaller than image dimensions.");

    /// <summary>快速 AVX2 16-bit 單通道陰影模糊與合成路徑（Decal 邊界、單租緩衝零 Pool Miss）。</summary>
    internal static RgbaImage ProcessFastDropShadow(
        RgbaImage src, float dx, float dy, float sx, float sy, Color color, bool shadowOnly)
    {
        byte[] dst = GC.AllocateUninitializedArray<byte>(src.Width * src.Height * 4);
        bool hasAlpha = ProcessFastDropShadowInto(src, dst, dx, dy, sx, sy, color, shadowOnly);
        return new RgbaImage(src.Width, src.Height, dst, hasAlpha);
    }

    /// <summary>零 LOH 快速 AVX2 單通道陰影模糊與合成路徑，直接寫入呼叫端緩衝區。</summary>
    internal static bool ProcessFastDropShadowInto(
        RgbaImage src, byte[] dst, float dx, float dy, float sx, float sy, Color color, bool shadowOnly)
    {
        int w = src.Width, h = src.Height;
        if (w <= 0 || h <= 0)
            return false;
        int n = checked(w * h);
        long neededBytes = (long)n << 2;
        byte[] s = src.RgbaPixels;
        if (neededBytes > dst.Length || neededBytes > s.Length)
            ThrowInvalidDropShadowBounds();
        if (!shadowOnly && !src.HasNonOpaqueAlpha)
        {
            s.AsSpan(0, (int)neededBytes).CopyTo(dst);
            return false;
        }
        if (TryProcessPyramidDropShadowInto(src, dst, dx, dy, sx, sy, color, shadowOnly, out bool pyramidAlpha))
        {
            return pyramidAlpha;
        }
        ComputeBoxRadii3Pass(sx, out int rx0, out int rx1, out int rx2);
        ComputeBoxRadii3Pass(sy, out int ry0, out int ry1, out int ry2);

        int rx0C = Math.Min(rx0, w - 1);
        int rx1C = Math.Min(rx1, w - 1);
        int rx2C = Math.Min(rx2, w - 1);
        int ry0C = Math.Min(ry0, h - 1);
        int ry1C = Math.Min(ry1, h - 1);
        int ry2C = Math.Min(ry2, h - 1);
        int idxDx = (int)MathF.Round(dx), idxDy = (int)MathF.Round(dy);

        byte[] midAlpha = ArrayPool<byte>.Shared.Rent(n);

        try
        {
            const int rowBatch = 16;
            int rowBatches = (h + rowBatch - 1) / rowBatch;
            int bandStride = w * 16;
            int xStart = Math.Max(0, idxDx);
            int xEnd = Math.Min(w, w + idxDx);

            if (MorionExecutionOptions.EnableIntraImageMultiThreading && rowBatches > 1 && Environment.ProcessorCount > 1)
            {
                RunDropShadowHorizontalParallel(s, midAlpha, w, h, idxDx, idxDy, xStart, xEnd, rx0C, rx1C, rx2C, rowBatch, rowBatches, bandStride);
            }
            else
            {
                byte[] scratchPair = ArrayPool<byte>.Shared.Rent(bandStride * 2);
                try
                {
                    for (int batchIdx = 0; batchIdx < rowBatches; batchIdx++)
                        RunDropShadowHorizontalBatch(batchIdx, s, midAlpha, w, h, idxDx, idxDy, xStart, xEnd, rx0C, rx1C, rx2C, rowBatch, bandStride, scratchPair);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(scratchPair);
                }
            }

            const int bandPx = 64;
            int numBands = (w + bandPx - 1) / bandPx;
            int stripSize = h * bandPx;
            bool anyAlpha;

            if (MorionExecutionOptions.EnableIntraImageMultiThreading && numBands > 1 && Environment.ProcessorCount > 1)
            {
                anyAlpha = RunDropShadowVerticalParallel(s, midAlpha, dst, w, h, ry0C, ry1C, ry2C, color, shadowOnly, bandPx, numBands, stripSize);
            }
            else
            {
                anyAlpha = false;
                byte[] stripPair = ArrayPool<byte>.Shared.Rent(stripSize * 2);
                try
                {
                    for (int b = 0; b < numBands; b++)
                    {
                        if (RunDropShadowVerticalBand(b, s, midAlpha, dst, w, h, ry0C, ry1C, ry2C, color, shadowOnly, bandPx, stripSize, stripPair))
                            anyAlpha = true;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(stripPair);
                }
            }

            return anyAlpha;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(midAlpha);
        }
    }

    private static void RunDropShadowHorizontalParallel(
        byte[] s, byte[] midAlpha, int w, int h, int idxDx, int idxDy, int xStart, int xEnd,
        int rx0C, int rx1C, int rx2C, int rowBatch, int rowBatches, int bandStride)
    {
        Parallel.For(
            0,
            rowBatches,
            BlurParallelOptions,
            () => ArrayPool<byte>.Shared.Rent(bandStride * 2),
            (batchIdx, _, scratchPair) =>
            {
                RunDropShadowHorizontalBatch(batchIdx, s, midAlpha, w, h, idxDx, idxDy, xStart, xEnd, rx0C, rx1C, rx2C, rowBatch, bandStride, scratchPair);
                return scratchPair;
            },
            scratchPair => ArrayPool<byte>.Shared.Return(scratchPair));
    }

    private static void RunDropShadowHorizontalBatch(
        int batchIdx, byte[] s, byte[] midAlpha, int w, int h, int idxDx, int idxDy, int xStart, int xEnd,
        int rx0C, int rx1C, int rx2C, int rowBatch, int bandStride, byte[] scratchPair)
    {
        int yStart = batchIdx * rowBatch;
        int yEnd = Math.Min(h, yStart + rowBatch);
        Span<byte> bufA = scratchPair.AsSpan(0, bandStride);
        Span<byte> bufB = scratchPair.AsSpan(bandStride, bandStride);

        if ((Avx2.IsSupported || (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)) && yEnd - yStart == 16)
        {
            Gather16RowsAlphaDecal(s, w, h, yStart, idxDx, idxDy, xStart, xEnd, bufA);
            if (Avx2.IsSupported)
            {
                BoxBlurHorizontalQuad16Decal(bufA, bufB, w, rx0C);
                BoxBlurHorizontalQuad16Decal(bufB, bufA, w, rx1C);
                BoxBlurHorizontalQuad16Decal(bufA, bufB, w, rx2C);
            }
            else
            {
                BoxBlurHorizontalQuad16DecalVector128(bufA, bufB, w, rx0C);
                BoxBlurHorizontalQuad16DecalVector128(bufB, bufA, w, rx1C);
                BoxBlurHorizontalQuad16DecalVector128(bufA, bufB, w, rx2C);
            }
            ScatterBand16Alpha(bufB, midAlpha, w, yStart);
            return;
        }

        for (int y = yStart; y < yEnd; y++)
        {
            int sy0 = y - idxDy;
            if ((uint)sy0 >= (uint)h)
            {
                bufA[..w].Clear();
            }
            else
            {
                if (xStart > 0) bufA[..xStart].Clear();
                int srcRow = sy0 * w;
                for (int x = xStart; x < xEnd; x++)
                    bufA[x] = s[((srcRow + (x - idxDx)) * 4) + 3];
                if (xEnd < w) bufA[xEnd..w].Clear();
            }

            BoxBlurHorizontal1ByteRowDecal(bufA, bufB, w, rx0C);
            BoxBlurHorizontal1ByteRowDecal(bufB, bufA, w, rx1C);
            BoxBlurHorizontal1ByteRowDecal(bufA, midAlpha.AsSpan(y * w, w), w, rx2C);
        }
    }

    private static bool RunDropShadowVerticalParallel(
        byte[] s, byte[] midAlpha, byte[] dst, int w, int h, int ry0C, int ry1C, int ry2C,
        Color color, bool shadowOnly, int bandPx, int numBands, int stripSize)
    {
        int anyAlpha = 0;
        Parallel.For(
            0,
            numBands,
            BlurParallelOptions,
            () => ArrayPool<byte>.Shared.Rent(stripSize * 2),
            (b, _, stripPair) =>
            {
                if (RunDropShadowVerticalBand(b, s, midAlpha, dst, w, h, ry0C, ry1C, ry2C, color, shadowOnly, bandPx, stripSize, stripPair))
                    Interlocked.Exchange(ref anyAlpha, 1);
                return stripPair;
            },
            stripPair => ArrayPool<byte>.Shared.Return(stripPair));
        return anyAlpha != 0;
    }

    private static bool RunDropShadowVerticalBand(
        int b, byte[] s, byte[] midAlpha, byte[] dst, int w, int h, int ry0C, int ry1C, int ry2C,
        Color color, bool shadowOnly, int bandPx, int stripSize, byte[] stripPair)
    {
        int colStart = b * bandPx;
        int colLen = Math.Min(bandPx, w - colStart);
        Span<byte> stripA = stripPair.AsSpan(0, stripSize);
        Span<byte> stripB = stripPair.AsSpan(stripSize, stripSize);

        BoxBlurVerticalBytesDecal(midAlpha, w, colStart, stripA, colLen, 0, h, colLen, ry0C);
        BoxBlurVerticalBytesDecal(stripA, colLen, 0, stripB, colLen, 0, h, colLen, ry1C);
        return BoxBlurVerticalBytesDecalAndComposite(
            stripB, colLen, s, dst, w, colStart, h, colLen, ry2C, color, shadowOnly);
    }

    private static void BoxBlurHorizontalQuad16Decal(ReadOnlySpan<byte> src, Span<byte> dst, int w, int r)
    {
        if (r <= 0)
        {
            src[..(w * 16)].CopyTo(dst);
            return;
        }

        GetRecip16(r, out ushort recip, out ushort half);
        Vector256<ushort> vRecip = Vector256.Create(recip);
        Vector256<ushort> vHalf = Vector256.Create(half);

        Vector256<ushort> acc = Vector256<ushort>.Zero;
        int initEnd = Math.Min(w - 1, r);
        for (int k = 0; k <= initEnd; k++)
        {
            acc += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(k * 16, 16))).AsUInt16();
        }

        int leftEnd = Math.Min(w, r);
        for (int x = 0; x < leftEnd; x++)
        {
            Vector256<ushort> q = Avx2.MultiplyHigh(acc + vHalf, vRecip);
            Vector128<byte> packed = Sse2.PackUnsignedSaturate(q.GetLower().AsInt16(), q.GetUpper().AsInt16());
            MemoryMarshal.Write(dst.Slice(x * 16, 16), in packed);
            if (x + r + 1 < w)
            {
                acc += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice((x + r + 1) * 16, 16))).AsUInt16();
            }
        }

        int midEnd = Math.Max(leftEnd, w - r - 1);
        for (int x = leftEnd; x < midEnd; x++)
        {
            Vector256<ushort> q = Avx2.MultiplyHigh(acc + vHalf, vRecip);
            Vector128<byte> packed = Sse2.PackUnsignedSaturate(q.GetLower().AsInt16(), q.GetUpper().AsInt16());
            MemoryMarshal.Write(dst.Slice(x * 16, 16), in packed);
            Vector256<ushort> enter = Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice((x + r + 1) * 16, 16))).AsUInt16();
            Vector256<ushort> leave = Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice((x - r) * 16, 16))).AsUInt16();
            acc = acc + enter - leave;
        }

        for (int x = midEnd; x < w; x++)
        {
            Vector256<ushort> q = Avx2.MultiplyHigh(acc + vHalf, vRecip);
            Vector128<byte> packed = Sse2.PackUnsignedSaturate(q.GetLower().AsInt16(), q.GetUpper().AsInt16());
            MemoryMarshal.Write(dst.Slice(x * 16, 16), in packed);
            if (x - r >= 0)
            {
                acc -= Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice((x - r) * 16, 16))).AsUInt16();
            }
        }
    }

    private static void BoxBlurHorizontal1ByteRowDecal(ReadOnlySpan<byte> src, Span<byte> dst, int w, int r)
    {
        if (r <= 0)
        {
            src[..w].CopyTo(dst);
            return;
        }

        GetRecip16(r, out ushort recip, out ushort half);
        int acc = 0;
        int initEnd = Math.Min(w - 1, r);
        for (int k = 0; k <= initEnd; k++) acc += src[k];

        int leftEnd = Math.Min(w, r);
        for (int x = 0; x < leftEnd; x++)
        {
            dst[x] = (byte)(((acc + half) * recip) >> 16);
            if (x + r + 1 < w) acc += src[x + r + 1];
        }

        int midEnd = Math.Max(leftEnd, w - r - 1);
        for (int x = leftEnd; x < midEnd; x++)
        {
            dst[x] = (byte)(((acc + half) * recip) >> 16);
            acc += src[x + r + 1] - src[x - r];
        }

        for (int x = midEnd; x < w; x++)
        {
            dst[x] = (byte)(((acc + half) * recip) >> 16);
            if (x - r >= 0) acc -= src[x - r];
        }
    }

    private static void BoxBlurVerticalBytesDecal(
        ReadOnlySpan<byte> src, int srcStride, int srcColOff,
        Span<byte> dst, int dstStride, int dstColOff,
        int h, int colLen, int r)
    {
        if (r <= 0)
        {
            for (int y = 0; y < h; y++)
            {
                src.Slice((y * srcStride) + srcColOff, colLen).CopyTo(dst.Slice((y * dstStride) + dstColOff, colLen));
            }
            return;
        }

        GetRecip16(r, out ushort recip, out ushort half);
        int initEnd = Math.Min(h - 1, r);

        if (Avx512BW.IsSupported && colLen == 64)
        {
            Vector512<ushort> vRecip = Vector512.Create(recip);
            Vector512<ushort> vHalf = Vector512.Create(half);
            ref byte sRef = ref MemoryMarshal.GetReference(src);
            ref byte dRef = ref MemoryMarshal.GetReference(dst);

            Vector512<ushort> acc0 = Vector512<ushort>.Zero;
            Vector512<ushort> acc1 = Vector512<ushort>.Zero;
            for (int k = 0; k <= initEnd; k++)
            {
                int kOff = (k * srcStride) + srcColOff;
                acc0 = Avx512BW.Add(acc0, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sRef, (nuint)kOff)).AsUInt16());
                acc1 = Avx512BW.Add(acc1, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sRef, (nuint)(kOff + 32))).AsUInt16());
            }

            for (int y = 0; y < h; y++)
            {
                int dstOff = (y * dstStride) + dstColOff;
                Vector512<ushort> q0 = Avx512BW.MultiplyHigh(Avx512BW.Add(acc0, vHalf), vRecip);
                Vector512<ushort> q1 = Avx512BW.MultiplyHigh(Avx512BW.Add(acc1, vHalf), vRecip);
                Vector256<byte> p0 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(q0.GetLower().AsInt16(), q0.GetUpper().AsInt16()).AsUInt64(), 0b11_01_10_00).AsByte();
                Vector256<byte> p1 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(q1.GetLower().AsInt16(), q1.GetUpper().AsInt16()).AsUInt64(), 0b11_01_10_00).AsByte();
                p0.StoreUnsafe(ref dRef, (nuint)dstOff);
                p1.StoreUnsafe(ref dRef, (nuint)(dstOff + 32));

                int ey = y + r + 1;
                int ly = y - r;
                if (ey < h)
                {
                    int enterOff = (ey * srcStride) + srcColOff;
                    acc0 = Avx512BW.Add(acc0, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sRef, (nuint)enterOff)).AsUInt16());
                    acc1 = Avx512BW.Add(acc1, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sRef, (nuint)(enterOff + 32))).AsUInt16());
                }
                if (ly >= 0)
                {
                    int leaveOff = (ly * srcStride) + srcColOff;
                    acc0 = Avx512BW.Subtract(acc0, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sRef, (nuint)leaveOff)).AsUInt16());
                    acc1 = Avx512BW.Subtract(acc1, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sRef, (nuint)(leaveOff + 32))).AsUInt16());
                }
            }
            return;
        }

        if (Avx2.IsSupported && colLen == 64)
        {
            Vector256<ushort> vRecip = Vector256.Create(recip);
            Vector256<ushort> vHalf = Vector256.Create(half);

            Vector256<ushort> acc0 = Vector256<ushort>.Zero;
            Vector256<ushort> acc1 = Vector256<ushort>.Zero;
            Vector256<ushort> acc2 = Vector256<ushort>.Zero;
            Vector256<ushort> acc3 = Vector256<ushort>.Zero;
            for (int k = 0; k <= initEnd; k++)
            {
                int kOff = (k * srcStride) + srcColOff;
                acc0 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(kOff, 16))).AsUInt16();
                acc1 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(kOff + 16, 16))).AsUInt16();
                acc2 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(kOff + 32, 16))).AsUInt16();
                acc3 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(kOff + 48, 16))).AsUInt16();
            }

            for (int y = 0; y < h; y++)
            {
                int dstOff = (y * dstStride) + dstColOff;
                Vector256<ushort> q0 = Avx2.MultiplyHigh(acc0 + vHalf, vRecip);
                Vector256<ushort> q1 = Avx2.MultiplyHigh(acc1 + vHalf, vRecip);
                Vector256<ushort> q2 = Avx2.MultiplyHigh(acc2 + vHalf, vRecip);
                Vector256<ushort> q3 = Avx2.MultiplyHigh(acc3 + vHalf, vRecip);

                Vector128<byte> p0 = Sse2.PackUnsignedSaturate(q0.GetLower().AsInt16(), q0.GetUpper().AsInt16());
                Vector128<byte> p1 = Sse2.PackUnsignedSaturate(q1.GetLower().AsInt16(), q1.GetUpper().AsInt16());
                Vector128<byte> p2 = Sse2.PackUnsignedSaturate(q2.GetLower().AsInt16(), q2.GetUpper().AsInt16());
                Vector128<byte> p3 = Sse2.PackUnsignedSaturate(q3.GetLower().AsInt16(), q3.GetUpper().AsInt16());

                MemoryMarshal.Write(dst.Slice(dstOff, 16), in p0);
                MemoryMarshal.Write(dst.Slice(dstOff + 16, 16), in p1);
                MemoryMarshal.Write(dst.Slice(dstOff + 32, 16), in p2);
                MemoryMarshal.Write(dst.Slice(dstOff + 48, 16), in p3);

                int ey = y + r + 1;
                int ly = y - r;
                if (ey < h)
                {
                    int enterOff = (ey * srcStride) + srcColOff;
                    acc0 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(enterOff, 16))).AsUInt16();
                    acc1 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(enterOff + 16, 16))).AsUInt16();
                    acc2 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(enterOff + 32, 16))).AsUInt16();
                    acc3 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(enterOff + 48, 16))).AsUInt16();
                }
                if (ly >= 0)
                {
                    int leaveOff = (ly * srcStride) + srcColOff;
                    acc0 -= Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(leaveOff, 16))).AsUInt16();
                    acc1 -= Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(leaveOff + 16, 16))).AsUInt16();
                    acc2 -= Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(leaveOff + 32, 16))).AsUInt16();
                    acc3 -= Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(leaveOff + 48, 16))).AsUInt16();
                }
            }
            return;
        }

        if (Vector128.IsHardwareAccelerated && colLen >= 16)
        {
            BoxBlurVerticalBytesDecalVector128(src, srcStride, srcColOff, dst, dstStride, dstColOff, h, colLen, r);
            return;
        }

        Span<ushort> accArr = stackalloc ushort[colLen];
        accArr.Clear();
        for (int k = 0; k <= initEnd; k++)
        {
            int kOff = (k * srcStride) + srcColOff;
            for (int x = 0; x < colLen; x++) accArr[x] += src[kOff + x];
        }

        for (int y = 0; y < h; y++)
        {
            int dstOff = (y * dstStride) + dstColOff;
            for (int x = 0; x < colLen; x++)
            {
                dst[dstOff + x] = (byte)(((accArr[x] + half) * recip) >> 16);
            }
            int ey = y + r + 1;
            int ly = y - r;
            if (ey < h)
            {
                int enterOff = (ey * srcStride) + srcColOff;
                for (int x = 0; x < colLen; x++) accArr[x] += src[enterOff + x];
            }
            if (ly >= 0)
            {
                int leaveOff = (ly * srcStride) + srcColOff;
                for (int x = 0; x < colLen; x++) accArr[x] -= src[leaveOff + x];
            }
        }
    }

    private static bool BoxBlurVerticalBytesDecalAndComposite(
        ReadOnlySpan<byte> src, int srcStride, byte[] sPixels, byte[] dstPixels, int imgW, int colStart,
        int h, int colLen, int r, Color shadowColor, bool shadowOnly)
    {
        Span<byte> shRow = stackalloc byte[64];
        bool hasAnyNonOpaqueAlpha = false;
        int colorA = shadowColor.A;
        bool scaleShadowA = colorA < 255;

        ushort recip = 0, half = 0;
        if (r > 0) GetRecip16(r, out recip, out half);
        int initEnd = Math.Min(h - 1, r);

        if (r > 0 && Avx512BW.IsSupported && colLen == 64)
        {
            Vector512<ushort> vRecip = Vector512.Create(recip);
            Vector512<ushort> vHalf = Vector512.Create(half);
            Vector512<ushort> vColorA = Vector512.Create((ushort)colorA);
            Vector512<ushort> v128 = Vector512.Create((ushort)128);
            Vector512<ushort> v257 = Vector512.Create((ushort)257);
            ref byte sRef = ref MemoryMarshal.GetReference(src);
            ref byte shRef = ref MemoryMarshal.GetReference(shRow);

            Vector512<ushort> acc0 = Vector512<ushort>.Zero;
            Vector512<ushort> acc1 = Vector512<ushort>.Zero;
            for (int k = 0; k <= initEnd; k++)
            {
                int kOff = k * srcStride;
                acc0 = Avx512BW.Add(acc0, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sRef, (nuint)kOff)).AsUInt16());
                acc1 = Avx512BW.Add(acc1, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sRef, (nuint)(kOff + 32))).AsUInt16());
            }

            for (int y = 0; y < h; y++)
            {
                Vector512<ushort> q0 = Avx512BW.MultiplyHigh(Avx512BW.Add(acc0, vHalf), vRecip);
                Vector512<ushort> q1 = Avx512BW.MultiplyHigh(Avx512BW.Add(acc1, vHalf), vRecip);
                if (scaleShadowA)
                {
                    q0 = Avx512BW.MultiplyHigh(Avx512BW.Add(Avx512BW.MultiplyLow(q0, vColorA), v128), v257);
                    q1 = Avx512BW.MultiplyHigh(Avx512BW.Add(Avx512BW.MultiplyLow(q1, vColorA), v128), v257);
                }
                Vector256<byte> p0 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(q0.GetLower().AsInt16(), q0.GetUpper().AsInt16()).AsUInt64(), 0b11_01_10_00).AsByte();
                Vector256<byte> p1 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(q1.GetLower().AsInt16(), q1.GetUpper().AsInt16()).AsUInt64(), 0b11_01_10_00).AsByte();
                p0.StoreUnsafe(ref shRef, 0);
                p1.StoreUnsafe(ref shRef, 32);

                int ey = y + r + 1;
                int ly = y - r;
                if (ey < h)
                {
                    int enterOff = ey * srcStride;
                    acc0 = Avx512BW.Add(acc0, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sRef, (nuint)enterOff)).AsUInt16());
                    acc1 = Avx512BW.Add(acc1, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sRef, (nuint)(enterOff + 32))).AsUInt16());
                }
                if (ly >= 0)
                {
                    int leaveOff = ly * srcStride;
                    acc0 = Avx512BW.Subtract(acc0, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sRef, (nuint)leaveOff)).AsUInt16());
                    acc1 = Avx512BW.Subtract(acc1, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sRef, (nuint)(leaveOff + 32))).AsUInt16());
                }

                if (CompositeShadowBandRow(sPixels, dstPixels, imgW, colStart, y, 64, shRow, shadowColor, shadowOnly))
                    hasAnyNonOpaqueAlpha = true;
            }
            return hasAnyNonOpaqueAlpha;
        }

        if (r > 0 && Avx2.IsSupported && colLen == 64)
        {
            Vector256<ushort> vRecip = Vector256.Create(recip);
            Vector256<ushort> vHalf = Vector256.Create(half);
            Vector256<ushort> vColorA = Vector256.Create((ushort)colorA);
            Vector256<ushort> v128 = Vector256.Create((ushort)128);
            Vector256<ushort> v257 = Vector256.Create((ushort)257);

            Vector256<ushort> acc0 = Vector256<ushort>.Zero;
            Vector256<ushort> acc1 = Vector256<ushort>.Zero;
            Vector256<ushort> acc2 = Vector256<ushort>.Zero;
            Vector256<ushort> acc3 = Vector256<ushort>.Zero;
            for (int k = 0; k <= initEnd; k++)
            {
                int kOff = k * srcStride;
                acc0 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(kOff, 16))).AsUInt16();
                acc1 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(kOff + 16, 16))).AsUInt16();
                acc2 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(kOff + 32, 16))).AsUInt16();
                acc3 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(kOff + 48, 16))).AsUInt16();
            }

            for (int y = 0; y < h; y++)
            {
                Vector256<ushort> q0 = Avx2.MultiplyHigh(acc0 + vHalf, vRecip);
                Vector256<ushort> q1 = Avx2.MultiplyHigh(acc1 + vHalf, vRecip);
                Vector256<ushort> q2 = Avx2.MultiplyHigh(acc2 + vHalf, vRecip);
                Vector256<ushort> q3 = Avx2.MultiplyHigh(acc3 + vHalf, vRecip);
                if (scaleShadowA)
                {
                    q0 = Avx2.MultiplyHigh((q0 * vColorA) + v128, v257);
                    q1 = Avx2.MultiplyHigh((q1 * vColorA) + v128, v257);
                    q2 = Avx2.MultiplyHigh((q2 * vColorA) + v128, v257);
                    q3 = Avx2.MultiplyHigh((q3 * vColorA) + v128, v257);
                }

                Vector128<byte> p0 = Sse2.PackUnsignedSaturate(q0.GetLower().AsInt16(), q0.GetUpper().AsInt16());
                Vector128<byte> p1 = Sse2.PackUnsignedSaturate(q1.GetLower().AsInt16(), q1.GetUpper().AsInt16());
                Vector128<byte> p2 = Sse2.PackUnsignedSaturate(q2.GetLower().AsInt16(), q2.GetUpper().AsInt16());
                Vector128<byte> p3 = Sse2.PackUnsignedSaturate(q3.GetLower().AsInt16(), q3.GetUpper().AsInt16());

                MemoryMarshal.Write(shRow.Slice(0, 16), in p0);
                MemoryMarshal.Write(shRow.Slice(16, 16), in p1);
                MemoryMarshal.Write(shRow.Slice(32, 16), in p2);
                MemoryMarshal.Write(shRow.Slice(48, 16), in p3);

                int ey = y + r + 1;
                int ly = y - r;
                if (ey < h)
                {
                    int enterOff = ey * srcStride;
                    acc0 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(enterOff, 16))).AsUInt16();
                    acc1 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(enterOff + 16, 16))).AsUInt16();
                    acc2 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(enterOff + 32, 16))).AsUInt16();
                    acc3 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(enterOff + 48, 16))).AsUInt16();
                }
                if (ly >= 0)
                {
                    int leaveOff = ly * srcStride;
                    acc0 -= Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(leaveOff, 16))).AsUInt16();
                    acc1 -= Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(leaveOff + 16, 16))).AsUInt16();
                    acc2 -= Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(leaveOff + 32, 16))).AsUInt16();
                    acc3 -= Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(leaveOff + 48, 16))).AsUInt16();
                }

                if (CompositeShadowBandRow(sPixels, dstPixels, imgW, colStart, y, 64, shRow, shadowColor, shadowOnly))
                    hasAnyNonOpaqueAlpha = true;
            }
            return hasAnyNonOpaqueAlpha;
        }

        if (r > 0 && Vector128.IsHardwareAccelerated && colLen >= 16)
        {
            return BoxBlurVerticalBytesDecalAndCompositeVector128(
                src, srcStride, sPixels, dstPixels, imgW, colStart, h, colLen, r, shadowColor, shadowOnly);
        }

        Span<ushort> accArr = stackalloc ushort[colLen];
        accArr.Clear();
        if (r > 0)
        {
            for (int k = 0; k <= initEnd; k++)
            {
                int kOff = k * srcStride;
                for (int x = 0; x < colLen; x++) accArr[x] += src[kOff + x];
            }
        }

        for (int y = 0; y < h; y++)
        {
            if (r <= 0)
            {
                int sOff = y * srcStride;
                for (int x = 0; x < colLen; x++)
                {
                    byte a = src[sOff + x];
                    shRow[x] = scaleShadowA ? (byte)((((a * colorA) + 128) * 257) >> 16) : a;
                }
            }
            else
            {
                for (int x = 0; x < colLen; x++)
                {
                    int a = ((accArr[x] + half) * recip) >> 16;
                    shRow[x] = scaleShadowA ? (byte)((((a * colorA) + 128) * 257) >> 16) : (byte)a;
                }
                int ey = y + r + 1;
                int ly = y - r;
                if (ey < h)
                {
                    int enterOff = ey * srcStride;
                    for (int x = 0; x < colLen; x++) accArr[x] += src[enterOff + x];
                }
                if (ly >= 0)
                {
                    int leaveOff = ly * srcStride;
                    for (int x = 0; x < colLen; x++) accArr[x] -= src[leaveOff + x];
                }
            }

            if (CompositeShadowBandRow(sPixels, dstPixels, imgW, colStart, y, colLen, shRow, shadowColor, shadowOnly))
                hasAnyNonOpaqueAlpha = true;
        }
        return hasAnyNonOpaqueAlpha;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CompositeShadowBandRow(
        byte[] sPixels, byte[] dstPixels, int imgW, int colStart, int y, int colLen,
        ReadOnlySpan<byte> shRow, Color shadowColor, bool shadowOnly)
    {
        uint shadowRgb = (uint)shadowColor.R | ((uint)shadowColor.G << 8) | ((uint)shadowColor.B << 16);
        return CompositeShadowRowSimd(
            sPixels, dstPixels, imgW, y,
            ref MemoryMarshal.GetReference(shRow),
            shadowRgb, shadowColor, shadowOnly,
            colStart, colLen);
    }
}
