using System.Buffers;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Imaging;

public static partial class PngCodec
{
    /// <summary>
    /// 單遍融合平行 PNG 編碼：每個條帶僅在 L2 熱區以小批次完成 RGBA→RGB24、5 濾波器評估、
    /// 增量式 Adler-32、<c>DeflateStream</c> 壓縮與 CRC-32 計算，完全免除整幀 16 MB <c>allScanlines</c> 租借與雙屏障。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static byte[] EncodeRgba8FusedParallelToPngBytes(
        byte[] rgba,
        int width,
        int height,
        int bpp,
        int stride,
        int rowBytes,
        bool adaptiveFilter,
        CompressionLevel level,
        ReadOnlySpan<byte> prefixChunks,
        int maxDegreeOfParallelism)
    {
        int totalScanBytes = checked(height * rowBytes);
        int workerCount = maxDegreeOfParallelism > 1
            ? Math.Min(Environment.ProcessorCount, maxDegreeOfParallelism)
            : Environment.ProcessorCount;
        if (workerCount < 2 || totalScanBytes < 131_072 || height < 2)
        {
            return EncodeRgba8StreamingToPngBytes(
                rgba, width, height, bpp, stride, rowBytes, adaptiveFilter, level, prefixChunks);
        }

        int stripes = totalScanBytes >= 2_097_152
            ? Math.Min(height, Math.Clamp(totalScanBytes / 262_144, workerCount, Math.Min(32, workerCount * 2)))
            : Math.Min(height, PngParallelDeflate.ResolveStripeCount(totalScanBytes, maxDegreeOfParallelism));
        if (stripes < 2)
        {
            return EncodeRgba8StreamingToPngBytes(
                rgba, width, height, bpp, stride, rowBytes, adaptiveFilter, level, prefixChunks);
        }

        int srcStride = width * 4;
        int chunkRows = Math.Clamp(131_072 / rowBytes, 1, 32);
        int chunkBufCap = chunkRows * rowBytes;
        int filterScratchLen = adaptiveFilter ? stride * 4 : 0;
        int rgbRowsLen = bpp == 3 && adaptiveFilter ? stride * 2 : 0;
        int stripeArenaCap = chunkBufCap + filterScratchLen + rgbRowsLen;

        var chunkStreams = new PooledWriteStream[stripes];
        int[] chunkByteLens = new int[stripes];
        int[] inputLens = new int[stripes];
        uint[] adlers = new uint[stripes];
        uint[] stripeCrcs = new uint[stripes];

        try
        {
            int nextStripe = -1;
            int activeWorkers = Math.Min(workerCount, stripes);
            Parallel.For(0, activeWorkers, _ =>
            {
                byte[] arena = ArrayPool<byte>.Shared.Rent(stripeArenaCap);
                try
                {
                    while (true)
                    {
                        int s = Interlocked.Increment(ref nextStripe);
                        if (s >= stripes) break;

                        int rowStart = (int)(((long)s * height) / stripes);
                        int rowEnd = (int)(((long)(s + 1) * height) / stripes);
                        int stripeRows = rowEnd - rowStart;
                        int stripeScanBytes = stripeRows * rowBytes;
                        inputLens[s] = stripeScanBytes;

                        var ws = new PooledWriteStream(Math.Max(1024, stripeScanBytes / 3));
                        chunkStreams[s] = ws;
                        uint stripeAdler = 1u;

                        if (level != CompressionLevel.SmallestSize)
                        {
                            var deflater = new PngFastZlib.StreamingZlibDeflater(
                                ws.UnderlyingWriter, level, wrapZlib: false, emitSyncFlush: s < stripes - 1);
                            try
                            {
                                WriteFusedStripeFast(
                                    rgba, width, srcStride, bpp, stride, rowBytes, rowStart, rowEnd,
                                    chunkRows, chunkBufCap, adaptiveFilter, arena, ref deflater);
                                deflater.Finish();
                                stripeAdler = deflater.CurrentAdler32;
                                chunkByteLens[s] = ws.WrittenLength;
                            }
                            finally
                            {
                                deflater.Dispose();
                            }
                        }
                        else if (s < stripes - 1)
                        {
                            using var ds = new DeflateStream(ws, level, leaveOpen: true);
                            WriteFusedStripe(
                                rgba, width, srcStride, bpp, stride, rowBytes, rowStart, rowEnd,
                                chunkRows, chunkBufCap, adaptiveFilter, arena, ds, ref stripeAdler);
                            ds.Flush();
                            chunkByteLens[s] = (int)ws.Length;
                        }
                        else
                        {
                            using (var ds = new DeflateStream(ws, level, leaveOpen: true))
                            {
                                WriteFusedStripe(
                                    rgba, width, srcStride, bpp, stride, rowBytes, rowStart, rowEnd,
                                    chunkRows, chunkBufCap, adaptiveFilter, arena, ds, ref stripeAdler);
                            }
                            chunkByteLens[s] = (int)ws.Length;
                        }

                        adlers[s] = stripeAdler;
                        stripeCrcs[s] = UpdateCrc(0xFFFFFFFFu, ws.WrittenSpan.Slice(0, chunkByteLens[s])) ^ 0xFFFFFFFFu;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(arena);
                }
            });

            return PngParallelDeflate.AssembleParallelZlibPngBytes(
                prefixChunks, chunkStreams, chunkByteLens, inputLens, adlers, stripeCrcs, stripes, level);
        }
        finally
        {
            for (int s = 0; s < stripes; s++)
                chunkStreams[s]?.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void WriteFusedStripe(
        byte[] rgba,
        int width,
        int srcStride,
        int bpp,
        int stride,
        int rowBytes,
        int rowStart,
        int rowEnd,
        int chunkRows,
        int chunkBufCap,
        bool adaptiveFilter,
        byte[] arena,
        DeflateStream ds,
        ref uint stripeAdler)
    {
        if (adaptiveFilter)
        {
            ref byte outBase = ref MemoryMarshal.GetArrayDataReference(arena);
            ref byte scratchBase = ref Unsafe.Add(ref outBase, chunkBufCap);
            ref byte subRef = ref scratchBase;
            ref byte upRef = ref Unsafe.Add(ref scratchBase, stride);
            ref byte avgRef = ref Unsafe.Add(ref scratchBase, stride * 2);
            ref byte paethRef = ref Unsafe.Add(ref scratchBase, stride * 3);

            if (bpp == 3)
            {
                int prevOff = chunkBufCap + (stride * 4);
                int curOff = prevOff + stride;
                if (rowStart > 0)
                    PackRgbaRowToRgb24(rgba.AsSpan((rowStart - 1) * srcStride, srcStride), arena.AsSpan(prevOff, stride), width);

                for (int y = rowStart; y < rowEnd; y += chunkRows)
                {
                    int batchEnd = Math.Min(rowEnd, y + chunkRows);
                    int rows = batchEnd - y;
                    for (int ry = 0; ry < rows; ry++)
                    {
                        int curY = y + ry;
                        PackRgbaRowToRgb24(rgba.AsSpan(curY * srcStride, srcStride), arena.AsSpan(curOff, stride), width);
                        ref byte cur = ref Unsafe.Add(ref outBase, curOff);
                        ref byte prev = ref Unsafe.Add(ref outBase, prevOff);
                        ref byte dst = ref Unsafe.Add(ref outBase, ry * rowBytes);
                        FilterAdaptive5Row(ref cur, ref prev, ref dst, ref subRef, ref upRef, ref avgRef, ref paethRef, stride, 3, curY > 0);
                        (prevOff, curOff) = (curOff, prevOff);
                    }
                    int batchBytes = rows * rowBytes;
                    stripeAdler = PngFastZlib.UpdateAdler32(stripeAdler, arena.AsSpan(0, batchBytes));
                    ds.Write(arena, 0, batchBytes);
                }
            }
            else
            {
                ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(rgba);
                for (int y = rowStart; y < rowEnd; y += chunkRows)
                {
                    int batchEnd = Math.Min(rowEnd, y + chunkRows);
                    int rows = batchEnd - y;
                    for (int ry = 0; ry < rows; ry++)
                    {
                        int curY = y + ry;
                        bool hasPrev = curY > 0;
                        ref byte cur = ref Unsafe.Add(ref srcBase, curY * stride);
                        ref byte prev = ref (hasPrev ? ref Unsafe.Add(ref srcBase, (curY - 1) * stride) : ref cur);
                        ref byte dst = ref Unsafe.Add(ref outBase, ry * rowBytes);
                        FilterAdaptive5Row(ref cur, ref prev, ref dst, ref subRef, ref upRef, ref avgRef, ref paethRef, stride, 4, hasPrev);
                    }
                    int batchBytes = rows * rowBytes;
                    stripeAdler = PngFastZlib.UpdateAdler32(stripeAdler, arena.AsSpan(0, batchBytes));
                    ds.Write(arena, 0, batchBytes);
                }
            }
            return;
        }

        if (bpp == 3)
        {
            for (int y = rowStart; y < rowEnd; y += chunkRows)
            {
                int batchEnd = Math.Min(rowEnd, y + chunkRows);
                int rows = batchEnd - y;
                for (int ry = 0; ry < rows; ry++)
                {
                    int dstOff = ry * rowBytes;
                    arena[dstOff] = 0;
                    PackRgbaRowToRgb24(rgba.AsSpan((y + ry) * srcStride, srcStride), arena.AsSpan(dstOff + 1, stride), width);
                }
                int batchBytes = rows * rowBytes;
                stripeAdler = PngFastZlib.UpdateAdler32(stripeAdler, arena.AsSpan(0, batchBytes));
                ds.Write(arena, 0, batchBytes);
            }
        }
        else
        {
            for (int y = rowStart; y < rowEnd; y += chunkRows)
            {
                int batchEnd = Math.Min(rowEnd, y + chunkRows);
                int rows = batchEnd - y;
                for (int ry = 0; ry < rows; ry++)
                {
                    int dstOff = ry * rowBytes;
                    arena[dstOff] = 0;
                    rgba.AsSpan((y + ry) * stride, stride).CopyTo(arena.AsSpan(dstOff + 1, stride));
                }
                int batchBytes = rows * rowBytes;
                stripeAdler = PngFastZlib.UpdateAdler32(stripeAdler, arena.AsSpan(0, batchBytes));
                ds.Write(arena, 0, batchBytes);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void WriteFusedStripeFast(
        byte[] rgba,
        int width,
        int srcStride,
        int bpp,
        int stride,
        int rowBytes,
        int rowStart,
        int rowEnd,
        int chunkRows,
        int chunkBufCap,
        bool adaptiveFilter,
        byte[] arena,
        ref PngFastZlib.StreamingZlibDeflater deflater)
    {
        if (adaptiveFilter)
        {
            ref byte outBase = ref MemoryMarshal.GetArrayDataReference(arena);
            ref byte scratchBase = ref Unsafe.Add(ref outBase, chunkBufCap);
            ref byte subRef = ref scratchBase;
            ref byte upRef = ref Unsafe.Add(ref scratchBase, stride);
            ref byte avgRef = ref Unsafe.Add(ref scratchBase, stride * 2);
            ref byte paethRef = ref Unsafe.Add(ref scratchBase, stride * 3);

            if (bpp == 3)
            {
                int prevOff = chunkBufCap + (stride * 4);
                int curOff = prevOff + stride;
                if (rowStart > 0)
                    PackRgbaRowToRgb24(rgba.AsSpan((rowStart - 1) * srcStride, srcStride), arena.AsSpan(prevOff, stride), width);

                for (int y = rowStart; y < rowEnd; y += chunkRows)
                {
                    int batchEnd = Math.Min(rowEnd, y + chunkRows);
                    int rows = batchEnd - y;
                    for (int ry = 0; ry < rows; ry++)
                    {
                        int curY = y + ry;
                        PackRgbaRowToRgb24(rgba.AsSpan(curY * srcStride, srcStride), arena.AsSpan(curOff, stride), width);
                        ref byte cur = ref Unsafe.Add(ref outBase, curOff);
                        ref byte prev = ref Unsafe.Add(ref outBase, prevOff);
                        ref byte dst = ref Unsafe.Add(ref outBase, ry * rowBytes);
                        FilterAdaptive5Row(ref cur, ref prev, ref dst, ref subRef, ref upRef, ref avgRef, ref paethRef, stride, 3, curY > 0);
                        (prevOff, curOff) = (curOff, prevOff);
                    }
                    deflater.Write(arena.AsSpan(0, rows * rowBytes));
                }
            }
            else
            {
                ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(rgba);
                for (int y = rowStart; y < rowEnd; y += chunkRows)
                {
                    int batchEnd = Math.Min(rowEnd, y + chunkRows);
                    int rows = batchEnd - y;
                    for (int ry = 0; ry < rows; ry++)
                    {
                        int curY = y + ry;
                        bool hasPrev = curY > 0;
                        ref byte cur = ref Unsafe.Add(ref srcBase, curY * stride);
                        ref byte prev = ref (hasPrev ? ref Unsafe.Add(ref srcBase, (curY - 1) * stride) : ref cur);
                        ref byte dst = ref Unsafe.Add(ref outBase, ry * rowBytes);
                        FilterAdaptive5Row(ref cur, ref prev, ref dst, ref subRef, ref upRef, ref avgRef, ref paethRef, stride, 4, hasPrev);
                    }
                    deflater.Write(arena.AsSpan(0, rows * rowBytes));
                }
            }
            return;
        }

        if (bpp == 3)
        {
            for (int y = rowStart; y < rowEnd; y += chunkRows)
            {
                int batchEnd = Math.Min(rowEnd, y + chunkRows);
                int rows = batchEnd - y;
                for (int ry = 0; ry < rows; ry++)
                {
                    int dstOff = ry * rowBytes;
                    arena[dstOff] = 0;
                    PackRgbaRowToRgb24(rgba.AsSpan((y + ry) * srcStride, srcStride), arena.AsSpan(dstOff + 1, stride), width);
                }
                deflater.Write(arena.AsSpan(0, rows * rowBytes));
            }
        }
        else
        {
            for (int y = rowStart; y < rowEnd; y += chunkRows)
            {
                int batchEnd = Math.Min(rowEnd, y + chunkRows);
                int rows = batchEnd - y;
                for (int ry = 0; ry < rows; ry++)
                {
                    int dstOff = ry * rowBytes;
                    arena[dstOff] = 0;
                    rgba.AsSpan((y + ry) * stride, stride).CopyTo(arena.AsSpan(dstOff + 1, stride));
                }
                deflater.Write(arena.AsSpan(0, rows * rowBytes));
            }
        }
    }
}
