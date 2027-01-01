using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    private static ParallelOptions BlurParallelOptions => MorionExecutionOptions.GetParallelOptions();

    private static Vector128<byte> OpaqueAlphaMask128 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(0xFF000000u).AsByte(); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GetRecip16(int r, out ushort recip, out ushort half)
    {
        int k = (2 * r) + 1;
        recip = (ushort)((65536 + k - 1) / k);
        half = (ushort)r;
    }

    /// <summary>不透明影像快速 AVX2 16-bit 定點 3-pass Box Blur（水平融合聚散 + 64-byte L1 條帶 + 單租陣列零 Pool Miss）。</summary>
    internal static RgbaImage ProcessOpaqueInteger3PassBoxBlur(RgbaImage src, int w, int h, float sigmaX, float sigmaY)
    {
        ComputeBoxRadii3Pass(sigmaX, out int rx0, out int rx1, out int rx2);
        ComputeBoxRadii3Pass(sigmaY, out int ry0, out int ry1, out int ry2);

        int rx0C = Math.Min(rx0, w - 1);
        int rx1C = Math.Min(rx1, w - 1);
        int rx2C = Math.Min(rx2, w - 1);
        int ry0C = Math.Min(ry0, h - 1);
        int ry1C = Math.Min(ry1, h - 1);
        int ry2C = Math.Min(ry2, h - 1);

        if (TryProcessOpaqueFusedTranspose3PassBoxBlur(src, w, h, rx0C, rx1C, rx2C, ry0C, ry1C, ry2C, out RgbaImage fused))
        {
            return fused;
        }

        int rowBytes = w * 4;
        byte[] mid = ArrayPool<byte>.Shared.Rent(h * rowBytes);
        byte[] dst = GC.AllocateUninitializedArray<byte>(h * rowBytes);
        byte[] srcBytes = src.RgbaPixels;

        try
        {
            const int rowBatch = 16;
            int rowBatches = (h + rowBatch - 1) / rowBatch;
            int quadStride = w * 16;

            if (MorionExecutionOptions.EnableIntraImageMultiThreading && rowBatches > 1 && Environment.ProcessorCount > 1)
            {
                RunOpaqueBlurHorizontalParallel(srcBytes, mid, rowBytes, w, h, rx0C, rx1C, rx2C, rowBatch, rowBatches, quadStride);
            }
            else
            {
                byte[] scratchPair = ArrayPool<byte>.Shared.Rent(quadStride * 2);
                try
                {
                    for (int batchIdx = 0; batchIdx < rowBatches; batchIdx++)
                        RunOpaqueBlurHorizontalBatch(batchIdx, srcBytes, mid, rowBytes, w, h, rx0C, rx1C, rx2C, rowBatch, quadStride, scratchPair);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(scratchPair);
                }
            }

            const int bandBytes = 64; // 16 RGBA 像素垂直條帶（64B×512 = 32KB L1/L2 駐留）
            int numBands = (rowBytes + bandBytes - 1) / bandBytes;
            int stripSize = h * bandBytes;

            if (MorionExecutionOptions.EnableIntraImageMultiThreading && numBands > 1 && Environment.ProcessorCount > 1)
            {
                RunOpaqueBlurVerticalParallel(mid, dst, rowBytes, h, ry0C, ry1C, ry2C, bandBytes, numBands, stripSize);
            }
            else
            {
                byte[] stripPair = ArrayPool<byte>.Shared.Rent(stripSize * 2);
                try
                {
                    for (int b = 0; b < numBands; b++)
                        RunOpaqueBlurVerticalBand(b, mid, dst, rowBytes, h, ry0C, ry1C, ry2C, bandBytes, stripSize, stripPair);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(stripPair);
                }
            }

            return new RgbaImage(w, h, dst, hasNonOpaqueAlpha: false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(mid);
        }
    }

    private static void RunOpaqueBlurHorizontalParallel(
        byte[] srcBytes, byte[] mid, int rowBytes, int w, int h, int rx0C, int rx1C, int rx2C, int rowBatch, int rowBatches, int quadStride)
    {
        Parallel.For(
            0,
            rowBatches,
            BlurParallelOptions,
            () => ArrayPool<byte>.Shared.Rent(quadStride * 2),
            (batchIdx, _, scratchPair) =>
            {
                RunOpaqueBlurHorizontalBatch(batchIdx, srcBytes, mid, rowBytes, w, h, rx0C, rx1C, rx2C, rowBatch, quadStride, scratchPair);
                return scratchPair;
            },
            scratchPair => ArrayPool<byte>.Shared.Return(scratchPair));
    }

    private static void RunOpaqueBlurHorizontalBatch(
        int batchIdx, byte[] srcBytes, byte[] mid, int rowBytes, int w, int h, int rx0C, int rx1C, int rx2C, int rowBatch, int quadStride, byte[] scratchPair)
    {
        int yStart = batchIdx * rowBatch;
        int yEnd = Math.Min(h, yStart + rowBatch);
        int y = yStart;
        Span<byte> bufA = scratchPair.AsSpan(0, quadStride);
        Span<byte> bufB = scratchPair.AsSpan(quadStride, quadStride);

        if (Avx2.IsSupported)
        {
            for (; y + 4 <= yEnd; y += 4)
            {
                BoxBlurHorizontal4RowsGatherClamp(srcBytes, rowBytes, y, w, rx0C, bufA);
                BoxBlurHorizontalQuad16Clamp(bufA, bufB, w, rx1C);
                BoxBlurHorizontal4RowsScatterClamp(bufB, mid, rowBytes, y, w, rx2C);
            }
        }
        else if (!Avx2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && rx0C <= 127 && rx1C <= 127 && rx2C <= 127)
        {
            RunOpaqueBlurHorizontalBatchVector128(srcBytes, mid, rowBytes, w, ref y, yEnd, rx0C, rx1C, rx2C, bufA, bufB);
        }

        for (; y < yEnd; y++)
        {
            int rowOff = y * rowBytes;
            BoxBlurHorizontal1RowRgbaClamp(srcBytes, rowOff, bufA, 0, w, rx0C);
            BoxBlurHorizontal1RowRgbaClamp(bufA, 0, bufB, 0, w, rx1C);
            BoxBlurHorizontal1RowRgbaClamp(bufB, 0, mid, rowOff, w, rx2C, forceOpaqueAlpha: true);
        }
    }

    private static void RunOpaqueBlurVerticalParallel(
        byte[] mid, byte[] dst, int rowBytes, int h, int ry0C, int ry1C, int ry2C, int bandBytes, int numBands, int stripSize)
    {
        Parallel.For(
            0,
            numBands,
            BlurParallelOptions,
            () => ArrayPool<byte>.Shared.Rent(stripSize * 2),
            (b, _, stripPair) =>
            {
                RunOpaqueBlurVerticalBand(b, mid, dst, rowBytes, h, ry0C, ry1C, ry2C, bandBytes, stripSize, stripPair);
                return stripPair;
            },
            stripPair => ArrayPool<byte>.Shared.Return(stripPair));
    }

    private static void RunOpaqueBlurVerticalBand(
        int b, byte[] mid, byte[] dst, int rowBytes, int h, int ry0C, int ry1C, int ry2C, int bandBytes, int stripSize, byte[] stripPair)
    {
        int colStart = b * bandBytes;
        int colLen = Math.Min(bandBytes, rowBytes - colStart);
        Span<byte> stripA = stripPair.AsSpan(0, stripSize);
        Span<byte> stripB = stripPair.AsSpan(stripSize, stripSize);

        BoxBlurVerticalBytesClamp(mid, rowBytes, colStart, stripA, colLen, 0, h, colLen, ry0C, forceOpaqueAlpha: false);
        BoxBlurVerticalBytesClamp(stripA, colLen, 0, stripB, colLen, 0, h, colLen, ry1C, forceOpaqueAlpha: false);
        BoxBlurVerticalBytesClamp(stripB, colLen, 0, dst, rowBytes, colStart, h, colLen, ry2C, forceOpaqueAlpha: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Read4RowPixelsU16(ReadOnlySpan<byte> sSpan, int r0, int r1, int r2, int r3, int x)
    {
        int pxOff = x * 4;
        uint p0 = BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r0 + pxOff, 4));
        uint p1 = BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r1 + pxOff, 4));
        uint p2 = BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r2 + pxOff, 4));
        uint p3 = BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r3 + pxOff, 4));
        return Avx2.ConvertToVector256Int16(Vector128.Create(p0, p1, p2, p3).AsByte()).AsUInt16();
    }

    private static void BoxBlurHorizontal4RowsGatherClamp(
        byte[] src, int rowBytes, int y, int w, int r, Span<byte> dstQuad)
    {
        int r0 = y * rowBytes;
        int r1 = r0 + rowBytes;
        int r2 = r1 + rowBytes;
        int r3 = r2 + rowBytes;
        ReadOnlySpan<byte> sSpan = src;

        if (r <= 0)
        {
            for (int x = 0; x < w; x++)
            {
                int pxOff = x * 4;
                Vector128<byte> v = Vector128.Create(
                    BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r0 + pxOff, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r1 + pxOff, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r2 + pxOff, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r3 + pxOff, 4))).AsByte();
                MemoryMarshal.Write(dstQuad.Slice(x * 16, 16), in v);
            }
            return;
        }

        GetRecip16(r, out ushort recip, out ushort half);
        Vector256<ushort> vRecip = Vector256.Create(recip);
        Vector256<ushort> vHalf = Vector256.Create(half);

        Vector256<ushort> first = Read4RowPixelsU16(sSpan, r0, r1, r2, r3, 0);
        Vector256<ushort> last = Read4RowPixelsU16(sSpan, r0, r1, r2, r3, w - 1);
        Vector256<ushort> acc = first * (ushort)(r + 1);
        for (int k = 1; k <= r; k++)
        {
            acc += Read4RowPixelsU16(sSpan, r0, r1, r2, r3, Math.Min(k, w - 1));
        }

        int leftEnd = Math.Min(w, r + 1);
        for (int x = 0; x < leftEnd; x++)
        {
            Vector256<ushort> q = Avx2.MultiplyHigh(acc + vHalf, vRecip);
            Vector128<byte> packed = Sse2.PackUnsignedSaturate(q.GetLower().AsInt16(), q.GetUpper().AsInt16());
            MemoryMarshal.Write(dstQuad.Slice(x * 16, 16), in packed);
            Vector256<ushort> enter = x + r + 1 < w
                ? Read4RowPixelsU16(sSpan, r0, r1, r2, r3, x + r + 1)
                : last;
            acc = acc + enter - first;
        }

        int midEnd = Math.Max(leftEnd, w - r - 1);
        for (int x = leftEnd; x < midEnd; x++)
        {
            Vector256<ushort> q = Avx2.MultiplyHigh(acc + vHalf, vRecip);
            Vector128<byte> packed = Sse2.PackUnsignedSaturate(q.GetLower().AsInt16(), q.GetUpper().AsInt16());
            MemoryMarshal.Write(dstQuad.Slice(x * 16, 16), in packed);
            Vector256<ushort> enter = Read4RowPixelsU16(sSpan, r0, r1, r2, r3, x + r + 1);
            Vector256<ushort> leave = Read4RowPixelsU16(sSpan, r0, r1, r2, r3, x - r);
            acc = acc + enter - leave;
        }

        for (int x = midEnd; x < w; x++)
        {
            Vector256<ushort> q = Avx2.MultiplyHigh(acc + vHalf, vRecip);
            Vector128<byte> packed = Sse2.PackUnsignedSaturate(q.GetLower().AsInt16(), q.GetUpper().AsInt16());
            MemoryMarshal.Write(dstQuad.Slice(x * 16, 16), in packed);
            Vector256<ushort> leave = x - r >= 0
                ? Read4RowPixelsU16(sSpan, r0, r1, r2, r3, x - r)
                : first;
            acc = acc + last - leave;
        }
    }

    private static void BoxBlurHorizontalQuad16Clamp(ReadOnlySpan<byte> src, Span<byte> dst, int w, int r)
    {
        if (r <= 0)
        {
            src[..(w * 16)].CopyTo(dst);
            return;
        }

        GetRecip16(r, out ushort recip, out ushort half);
        Vector256<ushort> vRecip = Vector256.Create(recip);
        Vector256<ushort> vHalf = Vector256.Create(half);

        Vector256<ushort> first = Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src)).AsUInt16();
        Vector256<ushort> last = Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice((w - 1) * 16, 16))).AsUInt16();
        Vector256<ushort> acc = first * (ushort)(r + 1);
        for (int k = 1; k <= r; k++)
        {
            Vector128<byte> vk = MemoryMarshal.Read<Vector128<byte>>(src.Slice(Math.Min(k, w - 1) * 16, 16));
            acc += Avx2.ConvertToVector256Int16(vk).AsUInt16();
        }

        int leftEnd = Math.Min(w, r + 1);
        for (int x = 0; x < leftEnd; x++)
        {
            Vector256<ushort> q = Avx2.MultiplyHigh(acc + vHalf, vRecip);
            Vector128<byte> packed = Sse2.PackUnsignedSaturate(q.GetLower().AsInt16(), q.GetUpper().AsInt16());
            MemoryMarshal.Write(dst.Slice(x * 16, 16), in packed);
            Vector256<ushort> enter = x + r + 1 < w
                ? Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice((x + r + 1) * 16, 16))).AsUInt16()
                : last;
            acc = acc + enter - first;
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
            Vector256<ushort> leave = x - r >= 0
                ? Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice((x - r) * 16, 16))).AsUInt16()
                : first;
            acc = acc + last - leave;
        }
    }

    private static void BoxBlurHorizontal4RowsScatterClamp(
        ReadOnlySpan<byte> srcQuad, byte[] dst, int rowBytes, int y, int w, int r)
    {
        int r0 = y * rowBytes;
        int r1 = r0 + rowBytes;
        int r2 = r1 + rowBytes;
        int r3 = r2 + rowBytes;
        Span<byte> dSpan = dst;

        if (r <= 0)
        {
            for (int x = 0; x < w; x++)
            {
                int pxOff = x * 4;
                Vector128<uint> v = MemoryMarshal.Read<Vector128<uint>>(srcQuad.Slice(x * 16, 16));
                BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r0 + pxOff, 4), v.GetElement(0) | 0xFF000000u);
                BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r1 + pxOff, 4), v.GetElement(1) | 0xFF000000u);
                BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r2 + pxOff, 4), v.GetElement(2) | 0xFF000000u);
                BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r3 + pxOff, 4), v.GetElement(3) | 0xFF000000u);
            }
            return;
        }

        GetRecip16(r, out ushort recip, out ushort half);
        Vector256<ushort> vRecip = Vector256.Create(recip);
        Vector256<ushort> vHalf = Vector256.Create(half);
        Vector128<byte> vOpaque = OpaqueAlphaMask128;

        Vector256<ushort> first = Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(srcQuad)).AsUInt16();
        Vector256<ushort> last = Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(srcQuad.Slice((w - 1) * 16, 16))).AsUInt16();
        Vector256<ushort> acc = first * (ushort)(r + 1);
        for (int k = 1; k <= r; k++)
        {
            acc += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(srcQuad.Slice(Math.Min(k, w - 1) * 16, 16))).AsUInt16();
        }

        int leftEnd = Math.Min(w, r + 1);
        for (int x = 0; x < leftEnd; x++)
        {
            WriteScatterPixel(acc, vHalf, vRecip, vOpaque, dSpan, r0, r1, r2, r3, x);
            Vector256<ushort> enter = x + r + 1 < w
                ? Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(srcQuad.Slice((x + r + 1) * 16, 16))).AsUInt16()
                : last;
            acc = acc + enter - first;
        }

        int midEnd = Math.Max(leftEnd, w - r - 1);
        for (int x = leftEnd; x < midEnd; x++)
        {
            WriteScatterPixel(acc, vHalf, vRecip, vOpaque, dSpan, r0, r1, r2, r3, x);
            Vector256<ushort> enter = Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(srcQuad.Slice((x + r + 1) * 16, 16))).AsUInt16();
            Vector256<ushort> leave = Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(srcQuad.Slice((x - r) * 16, 16))).AsUInt16();
            acc = acc + enter - leave;
        }

        for (int x = midEnd; x < w; x++)
        {
            WriteScatterPixel(acc, vHalf, vRecip, vOpaque, dSpan, r0, r1, r2, r3, x);
            Vector256<ushort> leave = x - r >= 0
                ? Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(srcQuad.Slice((x - r) * 16, 16))).AsUInt16()
                : first;
            acc = acc + last - leave;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteScatterPixel(
        Vector256<ushort> acc, Vector256<ushort> vHalf, Vector256<ushort> vRecip, Vector128<byte> vOpaque,
        Span<byte> dSpan, int r0, int r1, int r2, int r3, int x)
    {
        Vector256<ushort> q = Avx2.MultiplyHigh(acc + vHalf, vRecip);
        Vector128<uint> packed = (Sse2.PackUnsignedSaturate(q.GetLower().AsInt16(), q.GetUpper().AsInt16()) | vOpaque).AsUInt32();
        int pxOff = x * 4;
        BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r0 + pxOff, 4), packed.GetElement(0));
        BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r1 + pxOff, 4), packed.GetElement(1));
        BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r2 + pxOff, 4), packed.GetElement(2));
        BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r3 + pxOff, 4), packed.GetElement(3));
    }

    private static void BoxBlurHorizontal1RowRgbaClamp(
        ReadOnlySpan<byte> src, int srcOff, Span<byte> dst, int dstOff, int w, int r, bool forceOpaqueAlpha = false)
    {
        int rowBytes = w * 4;
        if (r <= 0)
        {
            src.Slice(srcOff, rowBytes).CopyTo(dst.Slice(dstOff, rowBytes));
            if (forceOpaqueAlpha)
            {
                for (int x = 3; x < rowBytes; x += 4) dst[dstOff + x] = 255;
            }
            return;
        }

        GetRecip16(r, out ushort recip, out ushort half);
        int sr = src[srcOff] * (r + 1);
        int sg = src[srcOff + 1] * (r + 1);
        int sb = src[srcOff + 2] * (r + 1);
        int sa = forceOpaqueAlpha ? 0 : src[srcOff + 3] * (r + 1);
        for (int k = 1; k <= r; k++)
        {
            int ko = srcOff + (Math.Min(k, w - 1) * 4);
            sr += src[ko]; sg += src[ko + 1]; sb += src[ko + 2];
            if (!forceOpaqueAlpha) sa += src[ko + 3];
        }

        int lastOff = srcOff + ((w - 1) * 4);
        for (int x = 0; x < w; x++)
        {
            int doff = dstOff + (x * 4);
            dst[doff]     = (byte)(((sr + half) * recip) >> 16);
            dst[doff + 1] = (byte)(((sg + half) * recip) >> 16);
            dst[doff + 2] = (byte)(((sb + half) * recip) >> 16);
            dst[doff + 3] = forceOpaqueAlpha ? (byte)255 : (byte)(((sa + half) * recip) >> 16);

            int ent = x + r + 1 < w ? srcOff + ((x + r + 1) * 4) : lastOff;
            int lve = x - r >= 0 ? srcOff + ((x - r) * 4) : srcOff;
            sr += src[ent] - src[lve];
            sg += src[ent + 1] - src[lve + 1];
            sb += src[ent + 2] - src[lve + 2];
            if (!forceOpaqueAlpha) sa += src[ent + 3] - src[lve + 3];
        }
    }

    private static void BoxBlurVerticalBytesClamp(
        ReadOnlySpan<byte> src, int srcStride, int srcColOff,
        Span<byte> dst, int dstStride, int dstColOff,
        int h, int colLen, int r, bool forceOpaqueAlpha)
    {
        if (r <= 0)
        {
            for (int y = 0; y < h; y++)
            {
                Span<byte> d = dst.Slice((y * dstStride) + dstColOff, colLen);
                src.Slice((y * srcStride) + srcColOff, colLen).CopyTo(d);
                if (forceOpaqueAlpha)
                {
                    for (int x = 3; x < colLen; x += 4) d[x] = 255;
                }
            }
            return;
        }

        GetRecip16(r, out ushort recip, out ushort half);

        if (Avx2.IsSupported && colLen == 64)
        {
            Vector256<ushort> vRecip = Vector256.Create(recip);
            Vector256<ushort> vHalf = Vector256.Create(half);
            Vector256<ushort> vInit = Vector256.Create((ushort)(r + 1));
            Vector128<byte> vOpaque = OpaqueAlphaMask128;

            Vector256<ushort> acc0 = Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(srcColOff, 16))).AsUInt16() * vInit;
            Vector256<ushort> acc1 = Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(srcColOff + 16, 16))).AsUInt16() * vInit;
            Vector256<ushort> acc2 = Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(srcColOff + 32, 16))).AsUInt16() * vInit;
            Vector256<ushort> acc3 = Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(srcColOff + 48, 16))).AsUInt16() * vInit;

            for (int k = 1; k <= r; k++)
            {
                int kOff = (Math.Min(k, h - 1) * srcStride) + srcColOff;
                acc0 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(kOff, 16))).AsUInt16();
                acc1 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(kOff + 16, 16))).AsUInt16();
                acc2 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(kOff + 32, 16))).AsUInt16();
                acc3 += Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(kOff + 48, 16))).AsUInt16();
            }

            int lastRowOff = ((h - 1) * srcStride) + srcColOff;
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
                if (forceOpaqueAlpha)
                {
                    p0 |= vOpaque; p1 |= vOpaque; p2 |= vOpaque; p3 |= vOpaque;
                }

                MemoryMarshal.Write(dst.Slice(dstOff, 16), in p0);
                MemoryMarshal.Write(dst.Slice(dstOff + 16, 16), in p1);
                MemoryMarshal.Write(dst.Slice(dstOff + 32, 16), in p2);
                MemoryMarshal.Write(dst.Slice(dstOff + 48, 16), in p3);

                int enterOff = y + r + 1 < h ? ((y + r + 1) * srcStride) + srcColOff : lastRowOff;
                int leaveOff = y - r >= 0 ? ((y - r) * srcStride) + srcColOff : srcColOff;

                acc0 = acc0 + Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(enterOff, 16))).AsUInt16()
                            - Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(leaveOff, 16))).AsUInt16();
                acc1 = acc1 + Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(enterOff + 16, 16))).AsUInt16()
                            - Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(leaveOff + 16, 16))).AsUInt16();
                acc2 = acc2 + Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(enterOff + 32, 16))).AsUInt16()
                            - Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(leaveOff + 32, 16))).AsUInt16();
                acc3 = acc3 + Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(enterOff + 48, 16))).AsUInt16()
                            - Avx2.ConvertToVector256Int16(MemoryMarshal.Read<Vector128<byte>>(src.Slice(leaveOff + 48, 16))).AsUInt16();
            }
            return;
        }

        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && colLen >= 16 && r <= 127)
        {
            BoxBlurVerticalBytesClampVector128(src, srcStride, srcColOff, dst, dstStride, dstColOff, h, colLen, r, recip, half, forceOpaqueAlpha);
            return;
        }

        Span<ushort> accArr = stackalloc ushort[colLen];
        for (int x = 0; x < colLen; x++) accArr[x] = (ushort)(src[srcColOff + x] * (r + 1));
        for (int k = 1; k <= r; k++)
        {
            int kOff = (Math.Min(k, h - 1) * srcStride) + srcColOff;
            for (int x = 0; x < colLen; x++) accArr[x] += src[kOff + x];
        }

        int tailLastOff = ((h - 1) * srcStride) + srcColOff;
        for (int y = 0; y < h; y++)
        {
            int dstOff = (y * dstStride) + dstColOff;
            int enterOff = y + r + 1 < h ? ((y + r + 1) * srcStride) + srcColOff : tailLastOff;
            int leaveOff = y - r >= 0 ? ((y - r) * srcStride) + srcColOff : srcColOff;
            for (int x = 0; x < colLen; x++)
            {
                int a = accArr[x];
                dst[dstOff + x] = (forceOpaqueAlpha && (x & 3) == 3)
                    ? (byte)255
                    : (byte)(((a + half) * recip) >> 16);
                accArr[x] = (ushort)(a + src[enterOff + x] - src[leaveOff + x]);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void RunOpaqueBlurHorizontalBatchVector128(
        byte[] srcBytes, byte[] mid, int rowBytes, int w, ref int y, int yEnd,
        int rx0C, int rx1C, int rx2C, Span<byte> bufA, Span<byte> bufB)
    {
        if (!Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian || w <= 0 ||
            rx0C > 127 || rx1C > 127 || rx2C > 127)
        {
            return;
        }

        int quadLen = w * 16;
        if (bufA.Length < quadLen || bufB.Length < quadLen)
            return;

        for (; y + 4 <= yEnd; y += 4)
        {
            BoxBlurHorizontal4RowsGatherClampVector128(srcBytes, rowBytes, y, w, rx0C, bufA);
            BoxBlurHorizontalQuad16ClampVector128(bufA, bufB, w, rx1C);
            BoxBlurHorizontal4RowsScatterClampVector128(bufB, mid, rowBytes, y, w, rx2C);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Read4RowPixelsU16Vector128(
        ReadOnlySpan<byte> sSpan, int r0, int r1, int r2, int r3, int x,
        out Vector128<ushort> lo, out Vector128<ushort> hi)
    {
        int pxOff = x * 4;
        uint p0 = BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r0 + pxOff, 4));
        uint p1 = BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r1 + pxOff, 4));
        uint p2 = BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r2 + pxOff, 4));
        uint p3 = BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r3 + pxOff, 4));
        Vector128<byte> v = Vector128.Create(p0, p1, p2, p3).AsByte();
        lo = WidenBytesLoU16(v);
        hi = WidenBytesHiU16(v);
    }

    private static void BoxBlurHorizontal4RowsGatherClampVector128(
        byte[] src, int rowBytes, int y, int w, int r, Span<byte> dstQuad)
    {
        int r0 = y * rowBytes;
        int r1 = r0 + rowBytes;
        int r2 = r1 + rowBytes;
        int r3 = r2 + rowBytes;
        ReadOnlySpan<byte> sSpan = src;

        if (r <= 0)
        {
            for (int x = 0; x < w; x++)
            {
                int pxOff = x * 4;
                Vector128<byte> v = Vector128.Create(
                    BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r0 + pxOff, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r1 + pxOff, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r2 + pxOff, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(sSpan.Slice(r3 + pxOff, 4))).AsByte();
                MemoryMarshal.Write(dstQuad.Slice(x * 16, 16), in v);
            }
            return;
        }

        GetRecip16(r, out ushort recip, out ushort half);
        Vector128<ushort> vRecip = Vector128.Create(recip);
        Vector128<ushort> vHalf = Vector128.Create(half);

        Read4RowPixelsU16Vector128(sSpan, r0, r1, r2, r3, 0, out Vector128<ushort> firstLo, out Vector128<ushort> firstHi);
        Read4RowPixelsU16Vector128(sSpan, r0, r1, r2, r3, w - 1, out Vector128<ushort> lastLo, out Vector128<ushort> lastHi);
        ushort init = (ushort)(r + 1);
        Vector128<ushort> accLo = firstLo * init;
        Vector128<ushort> accHi = firstHi * init;
        for (int k = 1; k <= r; k++)
        {
            Read4RowPixelsU16Vector128(sSpan, r0, r1, r2, r3, Math.Min(k, w - 1), out Vector128<ushort> kLo, out Vector128<ushort> kHi);
            accLo += kLo;
            accHi += kHi;
        }

        int leftEnd = Math.Min(w, r + 1);
        for (int x = 0; x < leftEnd; x++)
        {
            Vector128<byte> packed = PackBytesSat(MulHighU16Blur(accLo + vHalf, vRecip), MulHighU16Blur(accHi + vHalf, vRecip));
            MemoryMarshal.Write(dstQuad.Slice(x * 16, 16), in packed);
            Vector128<ushort> enterLo, enterHi;
            if (x + r + 1 < w) Read4RowPixelsU16Vector128(sSpan, r0, r1, r2, r3, x + r + 1, out enterLo, out enterHi);
            else { enterLo = lastLo; enterHi = lastHi; }
            accLo = accLo + enterLo - firstLo;
            accHi = accHi + enterHi - firstHi;
        }

        int midEnd = Math.Max(leftEnd, w - r - 1);
        for (int x = leftEnd; x < midEnd; x++)
        {
            Vector128<byte> packed = PackBytesSat(MulHighU16Blur(accLo + vHalf, vRecip), MulHighU16Blur(accHi + vHalf, vRecip));
            MemoryMarshal.Write(dstQuad.Slice(x * 16, 16), in packed);
            Read4RowPixelsU16Vector128(sSpan, r0, r1, r2, r3, x + r + 1, out Vector128<ushort> enterLo, out Vector128<ushort> enterHi);
            Read4RowPixelsU16Vector128(sSpan, r0, r1, r2, r3, x - r, out Vector128<ushort> leaveLo, out Vector128<ushort> leaveHi);
            accLo = accLo + enterLo - leaveLo;
            accHi = accHi + enterHi - leaveHi;
        }

        for (int x = midEnd; x < w; x++)
        {
            Vector128<byte> packed = PackBytesSat(MulHighU16Blur(accLo + vHalf, vRecip), MulHighU16Blur(accHi + vHalf, vRecip));
            MemoryMarshal.Write(dstQuad.Slice(x * 16, 16), in packed);
            Vector128<ushort> leaveLo, leaveHi;
            if (x - r >= 0) Read4RowPixelsU16Vector128(sSpan, r0, r1, r2, r3, x - r, out leaveLo, out leaveHi);
            else { leaveLo = firstLo; leaveHi = firstHi; }
            accLo = accLo + lastLo - leaveLo;
            accHi = accHi + lastHi - leaveHi;
        }
    }

    private static void BoxBlurHorizontalQuad16ClampVector128(ReadOnlySpan<byte> src, Span<byte> dst, int w, int r)
    {
        if (r <= 0)
        {
            src[..(w * 16)].CopyTo(dst);
            return;
        }

        GetRecip16(r, out ushort recip, out ushort half);
        Vector128<ushort> vRecip = Vector128.Create(recip);
        Vector128<ushort> vHalf = Vector128.Create(half);

        Vector128<byte> firstB = MemoryMarshal.Read<Vector128<byte>>(src);
        Vector128<byte> lastB = MemoryMarshal.Read<Vector128<byte>>(src.Slice((w - 1) * 16, 16));
        Vector128<ushort> firstLo = WidenBytesLoU16(firstB), firstHi = WidenBytesHiU16(firstB);
        Vector128<ushort> lastLo = WidenBytesLoU16(lastB), lastHi = WidenBytesHiU16(lastB);
        ushort init = (ushort)(r + 1);
        Vector128<ushort> accLo = firstLo * init;
        Vector128<ushort> accHi = firstHi * init;
        for (int k = 1; k <= r; k++)
        {
            Vector128<byte> kb = MemoryMarshal.Read<Vector128<byte>>(src.Slice(Math.Min(k, w - 1) * 16, 16));
            accLo += WidenBytesLoU16(kb);
            accHi += WidenBytesHiU16(kb);
        }

        int leftEnd = Math.Min(w, r + 1);
        for (int x = 0; x < leftEnd; x++)
        {
            Vector128<byte> packed = PackBytesSat(MulHighU16Blur(accLo + vHalf, vRecip), MulHighU16Blur(accHi + vHalf, vRecip));
            MemoryMarshal.Write(dst.Slice(x * 16, 16), in packed);
            Vector128<ushort> enterLo, enterHi;
            if (x + r + 1 < w)
            {
                Vector128<byte> eb = MemoryMarshal.Read<Vector128<byte>>(src.Slice((x + r + 1) * 16, 16));
                enterLo = WidenBytesLoU16(eb);
                enterHi = WidenBytesHiU16(eb);
            }
            else { enterLo = lastLo; enterHi = lastHi; }
            accLo = accLo + enterLo - firstLo;
            accHi = accHi + enterHi - firstHi;
        }

        int midEnd = Math.Max(leftEnd, w - r - 1);
        for (int x = leftEnd; x < midEnd; x++)
        {
            Vector128<byte> packed = PackBytesSat(MulHighU16Blur(accLo + vHalf, vRecip), MulHighU16Blur(accHi + vHalf, vRecip));
            MemoryMarshal.Write(dst.Slice(x * 16, 16), in packed);
            Vector128<byte> eb = MemoryMarshal.Read<Vector128<byte>>(src.Slice((x + r + 1) * 16, 16));
            Vector128<byte> lb = MemoryMarshal.Read<Vector128<byte>>(src.Slice((x - r) * 16, 16));
            accLo = accLo + WidenBytesLoU16(eb) - WidenBytesLoU16(lb);
            accHi = accHi + WidenBytesHiU16(eb) - WidenBytesHiU16(lb);
        }

        for (int x = midEnd; x < w; x++)
        {
            Vector128<byte> packed = PackBytesSat(MulHighU16Blur(accLo + vHalf, vRecip), MulHighU16Blur(accHi + vHalf, vRecip));
            MemoryMarshal.Write(dst.Slice(x * 16, 16), in packed);
            Vector128<ushort> leaveLo, leaveHi;
            if (x - r >= 0)
            {
                Vector128<byte> lb = MemoryMarshal.Read<Vector128<byte>>(src.Slice((x - r) * 16, 16));
                leaveLo = WidenBytesLoU16(lb);
                leaveHi = WidenBytesHiU16(lb);
            }
            else { leaveLo = firstLo; leaveHi = firstHi; }
            accLo = accLo + lastLo - leaveLo;
            accHi = accHi + lastHi - leaveHi;
        }
    }

    private static void BoxBlurHorizontal4RowsScatterClampVector128(
        ReadOnlySpan<byte> srcQuad, byte[] dst, int rowBytes, int y, int w, int r)
    {
        int r0 = y * rowBytes;
        int r1 = r0 + rowBytes;
        int r2 = r1 + rowBytes;
        int r3 = r2 + rowBytes;
        Span<byte> dSpan = dst;

        if (r <= 0)
        {
            for (int x = 0; x < w; x++)
            {
                int pxOff = x * 4;
                Vector128<uint> v = MemoryMarshal.Read<Vector128<uint>>(srcQuad.Slice(x * 16, 16));
                BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r0 + pxOff, 4), v.GetElement(0) | 0xFF000000u);
                BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r1 + pxOff, 4), v.GetElement(1) | 0xFF000000u);
                BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r2 + pxOff, 4), v.GetElement(2) | 0xFF000000u);
                BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r3 + pxOff, 4), v.GetElement(3) | 0xFF000000u);
            }
            return;
        }

        GetRecip16(r, out ushort recip, out ushort half);
        Vector128<ushort> vRecip = Vector128.Create(recip);
        Vector128<ushort> vHalf = Vector128.Create(half);
        Vector128<byte> vOpaque = Vector128.Create(0xFF000000u).AsByte();

        Vector128<byte> firstB = MemoryMarshal.Read<Vector128<byte>>(srcQuad);
        Vector128<byte> lastB = MemoryMarshal.Read<Vector128<byte>>(srcQuad.Slice((w - 1) * 16, 16));
        Vector128<ushort> firstLo = WidenBytesLoU16(firstB), firstHi = WidenBytesHiU16(firstB);
        Vector128<ushort> lastLo = WidenBytesLoU16(lastB), lastHi = WidenBytesHiU16(lastB);
        ushort init = (ushort)(r + 1);
        Vector128<ushort> accLo = firstLo * init;
        Vector128<ushort> accHi = firstHi * init;
        for (int k = 1; k <= r; k++)
        {
            Vector128<byte> kb = MemoryMarshal.Read<Vector128<byte>>(srcQuad.Slice(Math.Min(k, w - 1) * 16, 16));
            accLo += WidenBytesLoU16(kb);
            accHi += WidenBytesHiU16(kb);
        }

        int leftEnd = Math.Min(w, r + 1);
        for (int x = 0; x < leftEnd; x++)
        {
            WriteScatterPixelVector128(accLo, accHi, vHalf, vRecip, vOpaque, dSpan, r0, r1, r2, r3, x);
            Vector128<ushort> enterLo, enterHi;
            if (x + r + 1 < w)
            {
                Vector128<byte> eb = MemoryMarshal.Read<Vector128<byte>>(srcQuad.Slice((x + r + 1) * 16, 16));
                enterLo = WidenBytesLoU16(eb);
                enterHi = WidenBytesHiU16(eb);
            }
            else { enterLo = lastLo; enterHi = lastHi; }
            accLo = accLo + enterLo - firstLo;
            accHi = accHi + enterHi - firstHi;
        }

        int midEnd = Math.Max(leftEnd, w - r - 1);
        for (int x = leftEnd; x < midEnd; x++)
        {
            WriteScatterPixelVector128(accLo, accHi, vHalf, vRecip, vOpaque, dSpan, r0, r1, r2, r3, x);
            Vector128<byte> eb = MemoryMarshal.Read<Vector128<byte>>(srcQuad.Slice((x + r + 1) * 16, 16));
            Vector128<byte> lb = MemoryMarshal.Read<Vector128<byte>>(srcQuad.Slice((x - r) * 16, 16));
            accLo = accLo + WidenBytesLoU16(eb) - WidenBytesLoU16(lb);
            accHi = accHi + WidenBytesHiU16(eb) - WidenBytesHiU16(lb);
        }

        for (int x = midEnd; x < w; x++)
        {
            WriteScatterPixelVector128(accLo, accHi, vHalf, vRecip, vOpaque, dSpan, r0, r1, r2, r3, x);
            Vector128<ushort> leaveLo, leaveHi;
            if (x - r >= 0)
            {
                Vector128<byte> lb = MemoryMarshal.Read<Vector128<byte>>(srcQuad.Slice((x - r) * 16, 16));
                leaveLo = WidenBytesLoU16(lb);
                leaveHi = WidenBytesHiU16(lb);
            }
            else { leaveLo = firstLo; leaveHi = firstHi; }
            accLo = accLo + lastLo - leaveLo;
            accHi = accHi + lastHi - leaveHi;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteScatterPixelVector128(
        Vector128<ushort> accLo, Vector128<ushort> accHi, Vector128<ushort> vHalf, Vector128<ushort> vRecip, Vector128<byte> vOpaque,
        Span<byte> dSpan, int r0, int r1, int r2, int r3, int x)
    {
        Vector128<uint> packed = (PackBytesSat(MulHighU16Blur(accLo + vHalf, vRecip), MulHighU16Blur(accHi + vHalf, vRecip)) | vOpaque).AsUInt32();
        int pxOff = x * 4;
        BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r0 + pxOff, 4), packed.GetElement(0));
        BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r1 + pxOff, 4), packed.GetElement(1));
        BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r2 + pxOff, 4), packed.GetElement(2));
        BinaryPrimitives.WriteUInt32LittleEndian(dSpan.Slice(r3 + pxOff, 4), packed.GetElement(3));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void BoxBlurVerticalBytesClampVector128(
        ReadOnlySpan<byte> src, int srcStride, int srcColOff,
        Span<byte> dst, int dstStride, int dstColOff,
        int h, int colLen, int r, ushort recip, ushort half, bool forceOpaqueAlpha)
    {
        if (h <= 0 || colLen <= 0) return;

        Vector128<ushort> vRecip = Vector128.Create(recip);
        Vector128<ushort> vHalf = Vector128.Create(half);
        Vector128<ushort> vInit = Vector128.Create((ushort)(r + 1));
        Vector128<byte> vOpaque = Vector128.Create(0xFF000000u).AsByte();
        int lastRowOff = ((h - 1) * srcStride) + srcColOff;

        int col = 0;
        for (; col + 16 <= colLen; col += 16)
        {
            Vector128<byte> firstB = MemoryMarshal.Read<Vector128<byte>>(src.Slice(srcColOff + col, 16));
            Vector128<ushort> accLo = WidenBytesLoU16(firstB) * vInit;
            Vector128<ushort> accHi = WidenBytesHiU16(firstB) * vInit;
            for (int k = 1; k <= r; k++)
            {
                int kOff = (Math.Min(k, h - 1) * srcStride) + srcColOff + col;
                Vector128<byte> kb = MemoryMarshal.Read<Vector128<byte>>(src.Slice(kOff, 16));
                accLo += WidenBytesLoU16(kb);
                accHi += WidenBytesHiU16(kb);
            }

            for (int y = 0; y < h; y++)
            {
                int dstOff = (y * dstStride) + dstColOff + col;
                Vector128<byte> p = PackBytesSat(MulHighU16Blur(accLo + vHalf, vRecip), MulHighU16Blur(accHi + vHalf, vRecip));
                if (forceOpaqueAlpha) p |= vOpaque;
                MemoryMarshal.Write(dst.Slice(dstOff, 16), in p);

                int enterOff = (y + r + 1 < h ? ((y + r + 1) * srcStride) + srcColOff : lastRowOff) + col;
                int leaveOff = (y - r >= 0 ? ((y - r) * srcStride) + srcColOff : srcColOff) + col;
                Vector128<byte> eb = MemoryMarshal.Read<Vector128<byte>>(src.Slice(enterOff, 16));
                Vector128<byte> lb = MemoryMarshal.Read<Vector128<byte>>(src.Slice(leaveOff, 16));
                accLo = accLo + WidenBytesLoU16(eb) - WidenBytesLoU16(lb);
                accHi = accHi + WidenBytesHiU16(eb) - WidenBytesHiU16(lb);
            }
        }

        for (; col < colLen; col++)
        {
            int acc = src[srcColOff + col] * (r + 1);
            for (int k = 1; k <= r; k++)
                acc += src[(Math.Min(k, h - 1) * srcStride) + srcColOff + col];

            for (int y = 0; y < h; y++)
            {
                int dstOff = (y * dstStride) + dstColOff + col;
                dst[dstOff] = (forceOpaqueAlpha && (col & 3) == 3)
                    ? (byte)255
                    : (byte)(((acc + half) * recip) >> 16);
                int enterOff = (y + r + 1 < h ? ((y + r + 1) * srcStride) + srcColOff : lastRowOff) + col;
                int leaveOff = (y - r >= 0 ? ((y - r) * srcStride) + srcColOff : srcColOff) + col;
                acc += src[enterOff] - src[leaveOff];
            }
        }
    }
}
