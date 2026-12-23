using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Morion.Graphics.Imaging;

/// <summary>純託管零相依 GIF87a/89a LZW 解碼器（支援全域／區域調色盤、透明色索引、4-pass 交錯與多幀動畫）。</summary>
public static partial class GifDecoder
{
    private const int MaxTableSize = 4096;

    [ThreadStatic]
    private static int[]? t_lzwOffsets;

    [ThreadStatic]
    private static ushort[]? t_lzwLengths;

    public static bool IsGif(ReadOnlySpan<byte> data) =>
        data.Length >= 10 &&
        data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F' &&
        data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a';

    public static bool TryDecode(ReadOnlySpan<byte> data, [NotNullWhen(true)] out RgbaImage? image) =>
        TryDecodeCore(data, reusableRgba: null, out image, out _, out _, out _, out _);

    /// <summary>將單幀 GIF 影像直接解碼至呼叫端緩衝區 <paramref name="destinationRgba"/>（零 LOH 配置）。</summary>
    public static bool TryDecodeInto(
        ReadOnlySpan<byte> data,
        byte[] destinationRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(destinationRgba);
        return TryDecodeCore(data, destinationRgba, out _, out width, out height, out hasNonOpaqueAlpha, out error);
    }

    private static bool TryDecodeCore(
        ReadOnlySpan<byte> data,
        byte[]? reusableRgba,
        out RgbaImage? image,
        out int outWidth,
        out int outHeight,
        out bool outHasAlpha,
        out string? error)
    {
        image = null;
        outWidth = 0;
        outHeight = 0;
        outHasAlpha = false;
        error = "GIF_DECODE_FAILED: Unsupported or corrupted GIF bitstream.";
        if (!IsGif(data) || data.Length < 13) return false;

        int logicalW = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2));
        int logicalH = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8, 2));
        if (logicalW <= 0 || logicalH <= 0 || (long)logicalW * logicalH > RgbaImage.MaxPixelCount)
            return false;

        byte packed = data[10];
        bool hasGct = (packed & 0x80) != 0;
        int gctCount = 1 << ((packed & 0x07) + 1);
        int pos = 13;

        int gctStart = -1, gctLen = 0;
        if (hasGct)
        {
            int gctBytes = gctCount * 3;
            if (pos + gctBytes > data.Length) return false;
            gctStart = pos;
            gctLen = gctBytes;
            pos += gctBytes;
        }

        int transparentIndex = -1;
        Span<uint> palRgba = stackalloc uint[256];

        while (pos < data.Length)
        {
            byte blockId = data[pos++];
            if (blockId == 0x3B) break;

            if (blockId == 0x21)
            {
                if (pos >= data.Length) break;
                byte extLabel = data[pos++];
                if (extLabel == 0xF9 && pos + 6 <= data.Length && data[pos] >= 4)
                {
                    byte gceFlags = data[pos + 1];
                    transparentIndex = (gceFlags & 0x01) != 0 ? data[pos + 4] : -1;
                }
                if (!SkipSubBlocks(data, ref pos)) break;
                continue;
            }

            if (blockId != 0x2C || pos + 9 > data.Length) break;

            int frameLeft = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
            int frameTop = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 2, 2));
            int frameW = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 4, 2));
            int frameH = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 6, 2));
            byte imgPacked = data[pos + 8];
            pos += 9;

            bool hasLct = (imgPacked & 0x80) != 0;
            bool interlaced = (imgPacked & 0x40) != 0;
            int palStart = gctStart, palLen = gctLen;
            if (hasLct)
            {
                int lctCount = 1 << ((imgPacked & 0x07) + 1);
                int lctBytes = lctCount * 3;
                if (pos + lctBytes > data.Length) break;
                palStart = pos;
                palLen = lctBytes;
                pos += lctBytes;
            }

            if (palStart < 0 || frameW <= 0 || frameH <= 0 || pos >= data.Length) break;

            int minCodeSize = data[pos++];
            if (minCodeSize is < 2 or > 11) break;

            int canvasBytes = checked(logicalW * logicalH * 4);
            if (reusableRgba is not null && reusableRgba.Length < canvasBytes)
            {
                error = $"DECODE_BUFFER_TOO_SMALL: Required {canvasBytes} bytes, got {reusableRgba.Length}.";
                return false;
            }

            PackPaletteRgba(data.Slice(palStart, palLen), palRgba);

            // Fast path: non-interlaced full-frame opaque single-frame GIF reads LZW directly across sub-blocks into RGBA canvas (zero double-scan, zero copy)
            if (!interlaced && frameLeft == 0 && frameTop == 0 &&
                frameW == logicalW && frameH == logicalH && transparentIndex < 0)
            {
                byte[] rgba = reusableRgba ?? GC.AllocateUninitializedArray<byte>(canvasBytes);
                bool ok = TryDecodeLzwDirectRgbaInlineSubBlocks(
                    data,
                    ref pos,
                    minCodeSize,
                    MemoryMarshal.Cast<byte, uint>(rgba.AsSpan(0, canvasBytes)),
                    palRgba);
                if (!ok) return false;
                outWidth = logicalW;
                outHeight = logicalH;
                outHasAlpha = false;
                image = reusableRgba is null ? new RgbaImage(logicalW, logicalH, rgba, hasNonOpaqueAlpha: false) : null;
                error = null;
                return true;
            }

            if (!CollectSubBlocksSpan(data, ref pos, out ReadOnlySpan<byte> lzwData, out byte[]? lzwBuf)) break;

            if ((long)frameW * frameH > RgbaImage.MaxPixelCount) break;
            int framePixels = checked(frameW * frameH);
            byte[] indexBuf = ArrayPool<byte>.Shared.Rent(framePixels);
            bool decodeOk;
            try
            {
                decodeOk = DecodeLzwInto(lzwData, minCodeSize, indexBuf.AsSpan(0, framePixels));
            }
            finally
            {
                if (lzwBuf is not null) ArrayPool<byte>.Shared.Return(lzwBuf);
            }

            if (!decodeOk)
            {
                ArrayPool<byte>.Shared.Return(indexBuf);
                return false;
            }

            byte[] canvas;
            if (reusableRgba is not null)
            {
                reusableRgba.AsSpan(0, canvasBytes).Clear();
                canvas = reusableRgba;
            }
            else
            {
                canvas = new byte[canvasBytes];
            }
            try
            {
                BlitFrameIndices(canvas, logicalW, logicalH, indexBuf, frameLeft, frameTop, frameW, frameH, interlaced, transparentIndex, palRgba);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(indexBuf);
            }

            bool guaranteedOpaque = frameLeft == 0 && frameTop == 0 &&
                                    frameW == logicalW && frameH == logicalH && transparentIndex < 0;
            bool hasAlpha = !guaranteedOpaque && RgbaImage.HasAnyNonOpaqueAlpha(canvas.AsSpan(0, canvasBytes), logicalW, logicalH);
            outWidth = logicalW;
            outHeight = logicalH;
            outHasAlpha = hasAlpha;
            image = reusableRgba is null ? new RgbaImage(logicalW, logicalH, canvas, hasAlpha) : null;
            error = null;
            return true;
        }

        return false;
    }

    public static bool TryDecodeAnimated(ReadOnlySpan<byte> data, [NotNullWhen(true)] out AnimatedImage? animated)
    {
        animated = null;
        if (!IsGif(data) || data.Length < 13) return false;

        int logicalW = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2));
        int logicalH = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8, 2));
        if (logicalW <= 0 || logicalH <= 0 || (long)logicalW * logicalH > RgbaImage.MaxPixelCount)
            return false;

        byte packed = data[10];
        bool hasGct = (packed & 0x80) != 0;
        int gctCount = 1 << ((packed & 0x07) + 1);
        int pos = 13;

        int gctStart = -1, gctLen = 0;
        if (hasGct)
        {
            int gctBytes = gctCount * 3;
            if (pos + gctBytes > data.Length) return false;
            gctStart = pos;
            gctLen = gctBytes;
            pos += gctBytes;
        }

        int transparentIndex = -1;
        int delayMs = 100;
        int loopCount = 0;
        var disposal = FrameDisposalMethod.None;
        byte[] canvas = new byte[logicalW * logicalH * 4];
        byte[]? prevCanvas = null;
        var frames = new List<ImageFrame>(4);
        Span<uint> palRgba = stackalloc uint[256];

        while (pos < data.Length)
        {
            byte blockId = data[pos++];
            if (blockId == 0x3B) break;

            if (blockId == 0x21)
            {
                if (pos >= data.Length) break;
                byte extLabel = data[pos++];
                if (extLabel == 0xF9 && pos + 6 <= data.Length && data[pos] >= 4)
                {
                    byte gceFlags = data[pos + 1];
                    int dispCode = (gceFlags >> 2) & 0x07;
                    disposal = dispCode switch
                    {
                        1 => FrameDisposalMethod.DoNotDispose,
                        2 => FrameDisposalMethod.RestoreBackground,
                        3 => FrameDisposalMethod.RestorePrevious,
                        _ => FrameDisposalMethod.None
                    };
                    delayMs = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 2, 2)) * 10;
                    transparentIndex = (gceFlags & 0x01) != 0 ? data[pos + 4] : -1;
                    if (!SkipSubBlocks(data, ref pos)) break;
                }
                else if (extLabel == 0xFF)
                {
                    if (CollectSubBlocksPooled(data, ref pos, out byte[]? appBuf, out int appLen))
                    {
                        try
                        {
                            if (appLen >= 14 &&
                                appBuf.AsSpan(0, 11).SequenceEqual("NETSCAPE2.0"u8) && appBuf![11] == 1)
                            {
                                loopCount = BinaryPrimitives.ReadUInt16LittleEndian(appBuf.AsSpan(12, 2));
                            }
                        }
                        finally
                        {
                            if (appBuf is not null) ArrayPool<byte>.Shared.Return(appBuf);
                        }
                    }
                    else
                    {
                        break;
                    }
                }
                else
                {
                    if (!SkipSubBlocks(data, ref pos)) break;
                }
                continue;
            }

            if (blockId != 0x2C || pos + 9 > data.Length) break;

            int frameLeft = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
            int frameTop = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 2, 2));
            int frameW = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 4, 2));
            int frameH = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 6, 2));
            byte imgPacked = data[pos + 8];
            pos += 9;

            bool hasLct = (imgPacked & 0x80) != 0;
            bool interlaced = (imgPacked & 0x40) != 0;
            int palStart = gctStart, palLen = gctLen;
            if (hasLct)
            {
                int lctCount = 1 << ((imgPacked & 0x07) + 1);
                int lctBytes = lctCount * 3;
                if (pos + lctBytes > data.Length) break;
                palStart = pos;
                palLen = lctBytes;
                pos += lctBytes;
            }

            if (palStart < 0 || frameW <= 0 || frameH <= 0 || pos >= data.Length) break;

            int minCodeSize = data[pos++];
            if (minCodeSize is < 2 or > 11) break;
            if (!CollectSubBlocksSpan(data, ref pos, out ReadOnlySpan<byte> lzwData, out byte[]? lzwBuf)) break;

            PackPaletteRgba(data.Slice(palStart, palLen), palRgba);

            if (disposal == FrameDisposalMethod.RestorePrevious)
            {
                prevCanvas ??= new byte[canvas.Length];
                Buffer.BlockCopy(canvas, 0, prevCanvas, 0, canvas.Length);
            }

            bool fullOpaque = !interlaced && frameLeft == 0 && frameTop == 0 &&
                              frameW == logicalW && frameH == logicalH && transparentIndex < 0;
            bool frameWroteTransparent = false;
            if (fullOpaque)
            {
                bool ok;
                try
                {
                    ok = DecodeLzwDirectRgba(
                        lzwData,
                        minCodeSize,
                        MemoryMarshal.Cast<byte, uint>(canvas.AsSpan()),
                        palRgba);
                }
                finally
                {
                    if (lzwBuf is not null) ArrayPool<byte>.Shared.Return(lzwBuf);
                }
                if (!ok) break;
            }
            else
            {
                if ((long)frameW * frameH > RgbaImage.MaxPixelCount) break;
                int framePixels = checked(frameW * frameH);
                byte[] indexBuf = ArrayPool<byte>.Shared.Rent(framePixels);
                bool decodeOk;
                try
                {
                    decodeOk = DecodeLzwInto(lzwData, minCodeSize, indexBuf.AsSpan(0, framePixels));
                }
                finally
                {
                    if (lzwBuf is not null) ArrayPool<byte>.Shared.Return(lzwBuf);
                }

                if (!decodeOk)
                {
                    ArrayPool<byte>.Shared.Return(indexBuf);
                    break;
                }

                try
                {
                    frameWroteTransparent = BlitFrameIndices(canvas, logicalW, logicalH, indexBuf, frameLeft, frameTop, frameW, frameH, interlaced, transparentIndex, palRgba);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(indexBuf);
                }
            }

            bool coversCanvas = frameLeft <= 0 && frameTop <= 0 && frameLeft + frameW >= logicalW && frameTop + frameH >= logicalH;
            bool guaranteedOpaque = (frames.Count == 0 && fullOpaque) || (coversCanvas && !frameWroteTransparent);
            byte[] snapshot = GC.AllocateUninitializedArray<byte>(canvas.Length);
            Buffer.BlockCopy(canvas, 0, snapshot, 0, canvas.Length);
            bool frameHasAlpha = !guaranteedOpaque && RgbaImage.HasAnyNonOpaqueAlpha(snapshot, logicalW, logicalH);
            frames.Add(new ImageFrame(new RgbaImage(logicalW, logicalH, snapshot, frameHasAlpha), delayMs, disposal));

            if (disposal == FrameDisposalMethod.RestoreBackground)
            {
                int rStart = Math.Max(0, frameTop);
                int rEnd = Math.Min(logicalH, frameTop + frameH);
                int c0 = Math.Max(0, frameLeft);
                int c1 = Math.Min(logicalW, frameLeft + frameW);
                if (c1 > c0)
                {
                    int clearBytes = (c1 - c0) * 4;
                    for (int r = rStart; r < rEnd; r++)
                    {
                        Array.Clear(canvas, ((r * logicalW) + c0) * 4, clearBytes);
                    }
                }
            }
            else if (disposal == FrameDisposalMethod.RestorePrevious && prevCanvas is not null)
            {
                Buffer.BlockCopy(prevCanvas, 0, canvas, 0, canvas.Length);
            }

            transparentIndex = -1;
            delayMs = 100;
            disposal = FrameDisposalMethod.None;
        }

        if (frames.Count == 0) return false;
        animated = new AnimatedImage(logicalW, logicalH, loopCount, frames);
        return true;
    }

    private static void PackPaletteRgba(ReadOnlySpan<byte> palBytes, Span<uint> palRgba)
    {
        int paletteEntries = Math.Min(256, palBytes.Length / 3);
        uint fallbackColor = paletteEntries > 0
            ? (uint)(palBytes[0] | (palBytes[1] << 8) | (palBytes[2] << 16) | (255 << 24))
            : 0xFF000000u;
        ref byte src = ref MemoryMarshal.GetReference(palBytes);
        ref uint dst = ref MemoryMarshal.GetReference(palRgba);
        for (int pi = 0, off = 0; pi < paletteEntries; pi++, off += 3)
        {
            Unsafe.Add(ref dst, pi) = (uint)(
                Unsafe.Add(ref src, off) |
                (Unsafe.Add(ref src, off + 1) << 8) |
                (Unsafe.Add(ref src, off + 2) << 16) |
                (255 << 24));
        }
        if (paletteEntries < 256)
        {
            palRgba[paletteEntries..].Fill(fallbackColor);
        }
    }

    private static bool BlitFrameIndices(
        byte[] canvas, int logicalW, int logicalH,
        byte[] indices, int frameLeft, int frameTop, int frameW, int frameH,
        bool interlaced, int transparentIndex, ReadOnlySpan<uint> palRgba)
    {
        ref uint dstBase = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetArrayDataReference(canvas));
        ref byte idxBase = ref MemoryMarshal.GetArrayDataReference(indices);
        ref uint palRef = ref MemoryMarshal.GetReference(palRgba);

        int colStart = Math.Max(0, -frameLeft);
        int colEnd = Math.Min(frameW, logicalW - frameLeft);
        if (colStart >= colEnd) return false;

        bool hasTrans = (uint)transparentIndex < 256u;
        byte transByte = (byte)transparentIndex;
        bool sawTransparent = false;

        for (int row = 0; row < frameH; row++)
        {
            int targetY = frameTop + (interlaced ? UninterlaceRow(row, frameH) : row);
            if ((uint)targetY >= (uint)logicalH) continue;

            ref byte srcRow = ref Unsafe.Add(ref idxBase, row * frameW);
            ref uint dstRow = ref Unsafe.Add(ref dstBase, (targetY * logicalW) + frameLeft);

            if (!hasTrans)
            {
                int col = colStart;
                int limit4 = colEnd - 3;
                for (; col < limit4; col += 4)
                {
                    Unsafe.Add(ref dstRow, col) = Unsafe.Add(ref palRef, Unsafe.Add(ref srcRow, col));
                    Unsafe.Add(ref dstRow, col + 1) = Unsafe.Add(ref palRef, Unsafe.Add(ref srcRow, col + 1));
                    Unsafe.Add(ref dstRow, col + 2) = Unsafe.Add(ref palRef, Unsafe.Add(ref srcRow, col + 2));
                    Unsafe.Add(ref dstRow, col + 3) = Unsafe.Add(ref palRef, Unsafe.Add(ref srcRow, col + 3));
                }
                for (; col < colEnd; col++)
                {
                    Unsafe.Add(ref dstRow, col) = Unsafe.Add(ref palRef, Unsafe.Add(ref srcRow, col));
                }
            }
            else
            {
                for (int col = colStart; col < colEnd; col++)
                {
                    byte idx = Unsafe.Add(ref srcRow, col);
                    if (idx != transByte)
                        Unsafe.Add(ref dstRow, col) = Unsafe.Add(ref palRef, idx);
                    else
                        sawTransparent = true;
                }
            }
        }
        return sawTransparent;
    }

    private static bool CollectSubBlocksSpan(ReadOnlySpan<byte> data, ref int pos, out ReadOnlySpan<byte> slice, out byte[]? rented)
    {
        if (pos < data.Length)
        {
            int firstSize = data[pos];
            if (firstSize == 0)
            {
                pos++;
                slice = ReadOnlySpan<byte>.Empty;
                rented = null;
                return true;
            }
            if (pos + 1 + firstSize < data.Length && data[pos + 1 + firstSize] == 0)
            {
                slice = data.Slice(pos + 1, firstSize);
                pos += 1 + firstSize + 1;
                rented = null;
                return true;
            }
        }
        if (CollectSubBlocksPooled(data, ref pos, out rented, out int totalLen))
        {
            slice = rented is null ? ReadOnlySpan<byte>.Empty : rented.AsSpan(0, totalLen);
            return true;
        }
        slice = ReadOnlySpan<byte>.Empty;
        rented = null;
        return false;
    }

    private static bool SkipSubBlocks(ReadOnlySpan<byte> data, ref int pos)
    {
        while (pos < data.Length)
        {
            int size = data[pos++];
            if (size == 0) return true;
            if (pos + size > data.Length) return false;
            pos += size;
        }
        return false;
    }

    private static bool CollectSubBlocksPooled(ReadOnlySpan<byte> data, ref int pos, out byte[]? buffer, out int totalLen)
    {
        int scan = pos;
        int total = 0;
        int dataLen = data.Length;
        ref byte srcRef = ref MemoryMarshal.GetReference(data);

        while (scan < dataLen)
        {
            int size = Unsafe.Add(ref srcRef, scan++);
            if (size == 0)
            {
                totalLen = total;
                if (total == 0)
                {
                    buffer = null;
                    pos = scan;
                    return true;
                }

                buffer = ArrayPool<byte>.Shared.Rent(total);
                ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(buffer);
                int dst = 0;
                while (pos < dataLen)
                {
                    int sz = Unsafe.Add(ref srcRef, pos++);
                    if (sz == 0) return true;
                    Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dstRef, dst), ref Unsafe.Add(ref srcRef, pos), (uint)sz);
                    dst += sz;
                    pos += sz;
                }
                return true;
            }
            if (scan + size > dataLen)
            {
                buffer = null;
                totalLen = 0;
                return false;
            }
            total += size;
            scan += size;
        }

        buffer = null;
        totalLen = 0;
        return false;
    }

    private static bool DecodeLzwDirectRgba(ReadOnlySpan<byte> lzwData, int minCodeSize, Span<uint> output, ReadOnlySpan<uint> palRgba)
    {
        int clearCode = 1 << minCodeSize;
        int eoiCode = clearCode + 1;
        int nextCode = eoiCode + 1;
        int codeSize = minCodeSize + 1;
        int codeLimit = 1 << codeSize;
        int mask = codeLimit - 1;

        int[] offsetsArr = t_lzwOffsets ??= new int[MaxTableSize];
        ushort[] lengthsArr = t_lzwLengths ??= new ushort[MaxTableSize];

        ref int offsets = ref MemoryMarshal.GetArrayDataReference(offsetsArr);
        ref ushort lengths = ref MemoryMarshal.GetArrayDataReference(lengthsArr);
        ref byte src = ref MemoryMarshal.GetReference(lzwData);
        ref uint dst = ref MemoryMarshal.GetReference(output);
        ref uint palRef = ref MemoryMarshal.GetReference(palRgba);

        int expectedPixels = output.Length;
        int dataLen = lzwData.Length;
        int outPos = 0, bytePos = 0, prevCode = -1, prevStart = 0, prevLen = 0;
        ulong bitBuffer = 0;
        int bitCount = 0;

        while (outPos < expectedPixels)
        {
            if (bitCount < codeSize)
            {
                if (BitConverter.IsLittleEndian && bytePos + 8 <= dataLen)
                {
                    ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, bytePos));
                    bitBuffer |= word << bitCount;
                    bytePos += (63 - bitCount) >> 3;
                    bitCount |= 56;
                }
                else
                {
                    while (bitCount < codeSize)
                    {
                        if (bytePos >= dataLen)
                        {
                            if (outPos < expectedPixels) output[outPos..].Fill(palRgba[0]);
                            return true;
                        }
                        bitBuffer |= (ulong)Unsafe.Add(ref src, bytePos++) << bitCount;
                        bitCount += 8;
                    }
                }
            }

            int code = (int)bitBuffer & mask;
            bitBuffer >>= codeSize;
            bitCount -= codeSize;

            if (code == clearCode)
            {
                codeSize = minCodeSize + 1;
                codeLimit = 1 << codeSize;
                mask = codeLimit - 1;
                nextCode = eoiCode + 1;
                prevCode = -1;
                continue;
            }

            if (code == eoiCode) break;

            int curStart = outPos;
            int curLen;

            if (code < clearCode)
            {
                Unsafe.Add(ref dst, outPos++) = Unsafe.Add(ref palRef, code & 0xFF);
                curLen = 1;
            }
            else if (code < nextCode)
            {
                int srcOff = Unsafe.Add(ref offsets, code);
                int len = Unsafe.Add(ref lengths, code);
                int rem = expectedPixels - outPos;
                int toCopy = len <= rem ? len : rem;
                CopyPixelsNonOverlapping(ref dst, outPos, srcOff, toCopy);
                outPos += toCopy;
                curLen = len;
            }
            else if (code == nextCode && prevCode >= 0)
            {
                int rem = expectedPixels - outPos;
                int bodyCopy = prevLen <= rem ? prevLen : rem;
                CopyPixelsNonOverlapping(ref dst, outPos, prevStart, bodyCopy);
                if (prevLen < rem)
                {
                    Unsafe.Add(ref dst, outPos + prevLen) = Unsafe.Add(ref dst, prevStart);
                    outPos += prevLen + 1;
                }
                else
                {
                    outPos = expectedPixels;
                }
                curLen = prevLen + 1;
            }
            else
            {
                return false;
            }

            if (prevCode >= 0 && nextCode < MaxTableSize)
            {
                Unsafe.Add(ref offsets, nextCode) = prevStart;
                Unsafe.Add(ref lengths, nextCode) = (ushort)(prevLen + 1);
                nextCode++;
                if (nextCode == codeLimit && codeSize < 12)
                {
                    codeSize++;
                    codeLimit <<= 1;
                    mask = codeLimit - 1;
                }
            }

            prevCode = code;
            prevStart = curStart;
            prevLen = curLen;
        }

        if (outPos < expectedPixels) output[outPos..].Fill(palRgba[0]);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyPixelsNonOverlapping(ref uint dst, int dstOffset, int srcOffset, int count)
    {
        ref byte dPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dst, dstOffset));
        ref byte sPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dst, srcOffset));
        if (count == 2)
        {
            Unsafe.WriteUnaligned(ref dPtr, Unsafe.ReadUnaligned<ulong>(ref sPtr));
        }
        else if (count == 3)
        {
            Unsafe.WriteUnaligned(ref dPtr, Unsafe.ReadUnaligned<ulong>(ref sPtr));
            Unsafe.Add(ref dst, dstOffset + 2) = Unsafe.Add(ref dst, srcOffset + 2);
        }
        else if (count == 4)
        {
            Unsafe.WriteUnaligned(ref dPtr, Unsafe.ReadUnaligned<Vector128<byte>>(ref sPtr));
        }
        else if (count >= 5 && count <= 8)
        {
            Unsafe.WriteUnaligned(ref dPtr, Unsafe.ReadUnaligned<Vector128<byte>>(ref sPtr));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dPtr, (count << 2) - 16), Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref sPtr, (count << 2) - 16)));
        }
        else if (count == 1)
        {
            Unsafe.Add(ref dst, dstOffset) = Unsafe.Add(ref dst, srcOffset);
        }
        else
        {
            Unsafe.CopyBlockUnaligned(ref dPtr, ref sPtr, (uint)(count << 2));
        }
    }

    private static bool DecodeLzwInto(ReadOnlySpan<byte> lzwData, int minCodeSize, Span<byte> output)
    {
        int clearCode = 1 << minCodeSize;
        int eoiCode = clearCode + 1;
        int nextCode = eoiCode + 1;
        int codeSize = minCodeSize + 1;
        int codeLimit = 1 << codeSize;
        int mask = codeLimit - 1;

        int[] offsetsArr = t_lzwOffsets ??= new int[MaxTableSize];
        ushort[] lengthsArr = t_lzwLengths ??= new ushort[MaxTableSize];

        ref int offsets = ref MemoryMarshal.GetArrayDataReference(offsetsArr);
        ref ushort lengths = ref MemoryMarshal.GetArrayDataReference(lengthsArr);
        ref byte src = ref MemoryMarshal.GetReference(lzwData);
        ref byte dst = ref MemoryMarshal.GetReference(output);

        int expectedPixels = output.Length;
        int dataLen = lzwData.Length;
        int outPos = 0, bytePos = 0, prevCode = -1, prevStart = 0, prevLen = 0;
        ulong bitBuffer = 0;
        int bitCount = 0;

        while (outPos < expectedPixels)
        {
            if (bitCount < codeSize)
            {
                if (BitConverter.IsLittleEndian && bytePos + 8 <= dataLen)
                {
                    ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, bytePos));
                    bitBuffer |= word << bitCount;
                    bytePos += (63 - bitCount) >> 3;
                    bitCount |= 56;
                }
                else
                {
                    while (bitCount < codeSize)
                    {
                        if (bytePos >= dataLen)
                        {
                            if (outPos < expectedPixels) output[outPos..].Clear();
                            return true;
                        }
                        bitBuffer |= (ulong)Unsafe.Add(ref src, bytePos++) << bitCount;
                        bitCount += 8;
                    }
                }
            }

            int code = (int)bitBuffer & mask;
            bitBuffer >>= codeSize;
            bitCount -= codeSize;

            if (code == clearCode)
            {
                codeSize = minCodeSize + 1;
                codeLimit = 1 << codeSize;
                mask = codeLimit - 1;
                nextCode = eoiCode + 1;
                prevCode = -1;
                continue;
            }

            if (code == eoiCode) break;

            int curStart = outPos;
            int curLen;

            if (code < clearCode)
            {
                Unsafe.Add(ref dst, outPos++) = (byte)code;
                curLen = 1;
            }
            else if (code < nextCode)
            {
                int srcOff = Unsafe.Add(ref offsets, code);
                int len = Unsafe.Add(ref lengths, code);
                int rem = expectedPixels - outPos;
                int toCopy = len <= rem ? len : rem;
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dst, outPos), ref Unsafe.Add(ref dst, srcOff), (uint)toCopy);
                outPos += toCopy;
                curLen = len;
            }
            else if (code == nextCode && prevCode >= 0)
            {
                int rem = expectedPixels - outPos;
                int bodyCopy = prevLen <= rem ? prevLen : rem;
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dst, outPos), ref Unsafe.Add(ref dst, prevStart), (uint)bodyCopy);
                if (prevLen < rem)
                {
                    Unsafe.Add(ref dst, outPos + prevLen) = Unsafe.Add(ref dst, prevStart);
                    outPos += prevLen + 1;
                }
                else
                {
                    outPos = expectedPixels;
                }
                curLen = prevLen + 1;
            }
            else
            {
                return false;
            }

            if (prevCode >= 0 && nextCode < MaxTableSize)
            {
                Unsafe.Add(ref offsets, nextCode) = prevStart;
                Unsafe.Add(ref lengths, nextCode) = (ushort)(prevLen + 1);
                nextCode++;
                if (nextCode == codeLimit && codeSize < 12)
                {
                    codeSize++;
                    codeLimit <<= 1;
                    mask = codeLimit - 1;
                }
            }

            prevCode = code;
            prevStart = curStart;
            prevLen = curLen;
        }

        if (outPos < expectedPixels) output[outPos..].Clear();
        return true;
    }

    private static int UninterlaceRow(int rowIndex, int height)
    {
        ReadOnlySpan<int> starts = [0, 4, 2, 1];
        ReadOnlySpan<int> steps = [8, 8, 4, 2];
        int seen = 0;
        for (int pass = 0; pass < 4; pass++)
        {
            int first = starts[pass];
            if (first >= height) continue;
            int count = (height - first + steps[pass] - 1) / steps[pass];
            if (rowIndex < seen + count) return first + ((rowIndex - seen) * steps[pass]);
            seen += count;
        }
        return Math.Clamp(rowIndex, 0, height - 1);
    }
}
