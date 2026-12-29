using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

/// <summary>純託管零相依 BMP 解碼器（支援 1/4/8-bit 調色盤、RLE4/RLE8、16/24/32-bit BI_RGB、BI_BITFIELDS 與 BI_ALPHABITFIELDS）。</summary>
public static class BmpDecoder
{
    private const int BiRgb = 0;
    private const int BiRle8 = 1;
    private const int BiRle4 = 2;
    private const int BiBitfields = 3;
    private const int BiAlphaBitfields = 6;

    public static bool IsBmp(ReadOnlySpan<byte> data) =>
        data.Length >= 26 && data[0] == (byte)'B' && data[1] == (byte)'M';

    public static bool TryDecode(ReadOnlySpan<byte> data, [NotNullWhen(true)] out RgbaImage? image) =>
        TryDecodeCore(data, reusableRgba: null, out image, out _, out _, out _, out _);

    /// <summary>將 BMP 影像直接解碼至呼叫端緩衝區 <paramref name="destinationRgba"/>（零 LOH 配置）。</summary>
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
        error = "BMP_DECODE_FAILED: Unsupported or corrupted BMP bitstream.";
        if (!IsBmp(data)) return false;

        int pixelOffset = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(10, 4));
        int dibSize = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(14, 4));
        int width, rawHeight, compression = BiRgb, colorsUsed = 0;
        ushort planes, bpp;

        if (dibSize == 12)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(18, 2));
            rawHeight = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(20, 2));
            planes = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(22, 2));
            bpp = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(24, 2));
        }
        else if (dibSize >= 40 && data.Length >= 54)
        {
            width = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
            rawHeight = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(22, 4));
            planes = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(26, 2));
            bpp = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(28, 2));
            compression = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(30, 4));
            colorsUsed = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(46, 4));
        }
        else
        {
            return false;
        }

        bool topDown = rawHeight < 0;
        int height = rawHeight == int.MinValue ? 0 : Math.Abs(rawHeight);
        if (width <= 0 || height <= 0 || (long)width * height > RgbaImage.MaxPixelCount || planes != 1)
            return false;

        bool validFormat = bpp switch
        {
            1 => compression == BiRgb,
            4 => compression is BiRgb or BiRle4,
            8 => compression is BiRgb or BiRle8,
            24 => compression == BiRgb,
            16 or 32 => compression is BiRgb or BiBitfields or BiAlphaBitfields,
            _ => false
        };
        if (!validFormat) return false;

        if (bpp <= 8)
        {
            if (!TryDecodeIndexed(data, pixelOffset, dibSize, width, height, topDown, bpp, compression, colorsUsed, out RgbaImage? idxImg))
                return false;
            outWidth = idxImg.Width;
            outHeight = idxImg.Height;
            outHasAlpha = idxImg.HasNonOpaqueAlpha;
            if (reusableRgba is not null)
            {
                int need = checked(outWidth * outHeight * 4);
                if (reusableRgba.Length < need)
                {
                    error = $"DECODE_BUFFER_TOO_SMALL: Required {need} bytes, got {reusableRgba.Length}.";
                    return false;
                }
                idxImg.Pixels.Slice(0, need).CopyTo(reusableRgba);
            }
            else
            {
                image = idxImg;
            }
            error = null;
            return true;
        }

        int bytesPerPixel = bpp / 8;
        int stride = ((width * bytesPerPixel) + 3) & ~3;
        long minHeaderEnd = 14L + dibSize;
        if (compression == BiBitfields) minHeaderEnd = Math.Max(minHeaderEnd, 66L);
        else if (compression == BiAlphaBitfields) minHeaderEnd = Math.Max(minHeaderEnd, 70L);

        if (pixelOffset < minHeaderEnd || data.Length < minHeaderEnd || (long)pixelOffset + ((long)stride * height) > data.Length)
            return false;

        int requiredBytes = checked(width * height * 4);
        if (reusableRgba is not null && reusableRgba.Length < requiredBytes)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {requiredBytes} bytes, got {reusableRgba.Length}.";
            return false;
        }
        byte[] rgba = reusableRgba ?? GC.AllocateUninitializedArray<byte>(requiredBytes);
        outWidth = width;
        outHeight = height;

        if (bpp == 24)
        {
            if (!Ssse3.IsSupported && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && width >= 6)
                DecodeBgr24RowsPortableVector128(data, pixelOffset, stride, rgba, width, height, topDown);
            else
                DecodeBgr24Rows(data, pixelOffset, stride, rgba, width, height, topDown);
            outHasAlpha = false;
            image = reusableRgba is null ? new RgbaImage(width, height, rgba, hasNonOpaqueAlpha: false) : null;
            error = null;
            return true;
        }

        if (bpp == 32 && compression == BiRgb)
        {
            bool hasAlpha = DecodeBgra32Rows(data, pixelOffset, stride, rgba, width, height, topDown);
            outHasAlpha = hasAlpha;
            image = reusableRgba is null ? new RgbaImage(width, height, rgba, hasAlpha) : null;
            error = null;
            return true;
        }

        uint rM = 0x00FF0000u, gM = 0x0000FF00u, bM = 0x000000FFu, aM = 0xFF000000u;
        if (bpp == 16 && compression == BiRgb)
        {
            rM = 0x00007C00u; gM = 0x000003E0u; bM = 0x0000001Fu; aM = 0u;
        }
        else if (compression is BiBitfields or BiAlphaBitfields)
        {
            rM = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(54, 4));
            gM = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(58, 4));
            bM = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(62, 4));
            bool hasAlphaMask = dibSize >= 56 || compression == BiAlphaBitfields;
            aM = hasAlphaMask ? BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(66, 4)) : 0u;
        }

        if (!IsContiguousMask(rM) || !IsContiguousMask(gM) || !IsContiguousMask(bM) || !IsContiguousMask(aM))
            return false;

        int rShift = rM != 0 ? BitOperations.TrailingZeroCount(rM) : 0;
        int gShift = gM != 0 ? BitOperations.TrailingZeroCount(gM) : 0;
        int bShift = bM != 0 ? BitOperations.TrailingZeroCount(bM) : 0;
        int aShift = aM != 0 ? BitOperations.TrailingZeroCount(aM) : 0;
        int rBits = BitOperations.PopCount(rM), gBits = BitOperations.PopCount(gM), bBits = BitOperations.PopCount(bM), aBits = BitOperations.PopCount(aM);

        bool hasNonOpaqueAlpha = false;
        for (int sy = 0; sy < height; sy++)
        {
            int dstRow = (topDown ? sy : height - 1 - sy) * width * 4;
            int srcRow = pixelOffset + (sy * stride);
            for (int x = 0; x < width; x++)
            {
                int di = dstRow + (x * 4);
                uint px = bpp == 16
                    ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(srcRow + (x * 2), 2))
                    : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(srcRow + (x * 4), 4));
                byte r = ExtractScaledChannel(px, rM, rShift, rBits, 0);
                byte g = ExtractScaledChannel(px, gM, gShift, gBits, 0);
                byte b = ExtractScaledChannel(px, bM, bShift, bBits, 0);
                byte a = ExtractScaledChannel(px, aM, aShift, aBits, 255);
                if (a < 255) hasNonOpaqueAlpha = true;
                RgbaImage.SetRgba(rgba, di, r, g, b, a);
            }
        }

        outHasAlpha = hasNonOpaqueAlpha;
        image = reusableRgba is null ? new RgbaImage(width, height, rgba, hasNonOpaqueAlpha) : null;
        error = null;
        return true;
    }

    internal static void DecodeBgr24RowsForTest(
        ReadOnlySpan<byte> data, int pixelOffset, int stride,
        byte[] rgba, int width, int height, bool topDown)
    {
        if (width <= 0 || height <= 0)
            return;
        if (!Ssse3.IsSupported && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && width >= 6)
            DecodeBgr24RowsPortableVector128(data, pixelOffset, stride, rgba, width, height, topDown);
        else
            DecodeBgr24Rows(data, pixelOffset, stride, rgba, width, height, topDown);
    }

    internal static bool DecodeBgra32RowsForTest(
        ReadOnlySpan<byte> data, int pixelOffset, int stride,
        byte[] rgba, int width, int height, bool topDown) =>
        DecodeBgra32Rows(data, pixelOffset, stride, rgba, width, height, topDown);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DecodeBgr24Rows(
        ReadOnlySpan<byte> data, int pixelOffset, int stride,
        byte[] rgba, int width, int height, bool topDown)
    {
        ref byte srcBase = ref MemoryMarshal.GetReference(data);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(rgba);
        int dstStride = width * 4;

        bool useSsse3 = Ssse3.IsSupported && width >= 6;
        // 將 12 位元組 (4 像素 BGR24) 重排為 16 位元組 (4 像素 RGB0)，再 OR 0xFF000000 填滿 Alpha=255
        Vector128<byte> shufBgr24 = Vector128.Create(
            (byte)2, 1, 0, 0x80,
            5, 4, 3, 0x80,
            8, 7, 6, 0x80,
            11, 10, 9, 0x80);
        Vector128<byte> alphaFF = Vector128.Create(0xFF000000u).AsByte();

        for (int sy = 0; sy < height; sy++)
        {
            ref byte sRow = ref Unsafe.Add(ref srcBase, pixelOffset + (sy * stride));
            ref byte dRow = ref Unsafe.Add(ref dstBase, (topDown ? sy : height - 1 - sy) * dstStride);
            int x = 0;

            if (useSsse3)
            {
                // 每次讀取 16 位元組（使用前 12 位元組 = 4 像素），x <= width - 6 確保 3*x + 16 <= 3*width - 2 絕不越界
                int simdEnd = width - 6;
                for (; x <= simdEnd; x += 4)
                {
                    Vector128<byte> v = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRow, x * 3));
                    Vector128<byte> outPx = Sse2.Or(Ssse3.Shuffle(v, shufBgr24), alphaFF);
                    outPx.StoreUnsafe(ref Unsafe.Add(ref dRow, x << 2));
                }
            }

            for (; x < width; x++)
            {
                int si = x * 3;
                uint px = (uint)Unsafe.Add(ref sRow, si + 2) |
                          ((uint)Unsafe.Add(ref sRow, si + 1) << 8) |
                          ((uint)Unsafe.Add(ref sRow, si) << 16) |
                          0xFF000000u;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, x << 2), px);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void DecodeBgr24RowsPortableVector128(
        ReadOnlySpan<byte> data, int pixelOffset, int stride,
        byte[] rgba, int width, int height, bool topDown)
    {
        ref byte srcBase = ref MemoryMarshal.GetReference(data);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(rgba);
        int dstStride = width * 4;
        int simdEnd = width - 6;
        Vector128<byte> shufBgr24 = Vector128.Create(
            (byte)2, 1, 0, 0,
            5, 4, 3, 0,
            8, 7, 6, 0,
            11, 10, 9, 0);
        Vector128<byte> alphaFF = Vector128.Create(0xFF000000u).AsByte();

        for (int sy = 0; sy < height; sy++)
        {
            ref byte sRow = ref Unsafe.Add(ref srcBase, pixelOffset + (sy * stride));
            ref byte dRow = ref Unsafe.Add(ref dstBase, (topDown ? sy : height - 1 - sy) * dstStride);
            int x = 0;

            for (; x <= simdEnd; x += 4)
            {
                Vector128<byte> v = Vector128.LoadUnsafe(ref Unsafe.Add(ref sRow, x * 3));
                (Vector128.ShuffleNative(v, shufBgr24) | alphaFF).StoreUnsafe(ref Unsafe.Add(ref dRow, x << 2));
            }

            for (; x < width; x++)
            {
                int si = x * 3;
                uint px = (uint)Unsafe.Add(ref sRow, si + 2) |
                          ((uint)Unsafe.Add(ref sRow, si + 1) << 8) |
                          ((uint)Unsafe.Add(ref sRow, si) << 16) |
                          0xFF000000u;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, x << 2), px);
            }
        }
    }

    private static bool DecodeBgra32Rows(
        ReadOnlySpan<byte> data, int pixelOffset, int stride,
        byte[] rgba, int width, int height, bool topDown)
    {
        ref byte srcBase = ref MemoryMarshal.GetReference(data);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(rgba);
        int dstStride = width * 4;

        bool anyNonZeroAlpha = false;
        bool hasNonOpaqueAlpha = false;

        if (width <= 0 || height <= 0)
            return false;

        if (BitConverter.IsLittleEndian && Avx2.IsSupported && width >= 8)
        {
            Vector256<byte> shuf = Vector256.Create(
                (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
            Vector256<byte> orAlpha = Vector256<byte>.Zero;
            Vector256<byte> andAlpha = Vector256.Create((byte)0xFF);
            Vector256<byte> alphaOnlyMask = Vector256.Create(0xFF000000u).AsByte();
            Vector256<byte> rgbMask = Vector256.Create(0x00FFFFFFu).AsByte();
            Vector256<byte> allFF = Vector256.Create((byte)0xFF);

            int simdEnd = width - 7;
            for (int sy = 0; sy < height; sy++)
            {
                ref byte sRow = ref Unsafe.Add(ref srcBase, pixelOffset + (sy * stride));
                ref byte dRow = ref Unsafe.Add(ref dstBase, (topDown ? sy : height - 1 - sy) * dstStride);
                int x = 0;

                for (; x < simdEnd; x += 8)
                {
                    int bo = x << 2;
                    Vector256<byte> v = Vector256.LoadUnsafe(ref Unsafe.Add(ref sRow, bo));
                    Vector256<byte> sw = Avx2.Shuffle(v, shuf);
                    orAlpha = Avx2.Or(orAlpha, sw);
                    andAlpha = Avx2.And(andAlpha, sw);
                    sw.StoreUnsafe(ref Unsafe.Add(ref dRow, bo));
                }

                for (; x < width; x++)
                {
                    int bo = x << 2;
                    byte b = Unsafe.Add(ref sRow, bo);
                    byte g = Unsafe.Add(ref sRow, bo + 1);
                    byte r = Unsafe.Add(ref sRow, bo + 2);
                    byte a = Unsafe.Add(ref sRow, bo + 3);
                    if (a != 0) anyNonZeroAlpha = true;
                    if (a < 255) hasNonOpaqueAlpha = true;
                    Unsafe.Add(ref dRow, bo) = r;
                    Unsafe.Add(ref dRow, bo + 1) = g;
                    Unsafe.Add(ref dRow, bo + 2) = b;
                    Unsafe.Add(ref dRow, bo + 3) = a;
                }
            }

            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(orAlpha, alphaOnlyMask), Vector256<byte>.Zero)) != -1)
                anyNonZeroAlpha = true;
            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(andAlpha, rgbMask), allFF)) != -1)
                hasNonOpaqueAlpha = true;

            if (!anyNonZeroAlpha)
            {
                int totalBytes = checked(width * height * 4);
                int b = 0;
                for (; b <= totalBytes - 32; b += 32)
                {
                    ref byte p = ref Unsafe.Add(ref dstBase, b);
                    Avx2.Or(Vector256.LoadUnsafe(ref p), alphaOnlyMask).StoreUnsafe(ref p);
                }
                for (; b + 3 < totalBytes; b += 4) Unsafe.Add(ref dstBase, b + 3) = 255;
                hasNonOpaqueAlpha = false;
            }

            return hasNonOpaqueAlpha;
        }

        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && width >= 4)
        {
            return DecodeBgra32RowsVector128(ref srcBase, ref dstBase, pixelOffset, stride, dstStride, width, height, topDown);
        }

        for (int sy = 0; sy < height; sy++)
        {
            ref byte sRow = ref Unsafe.Add(ref srcBase, pixelOffset + (sy * stride));
            ref byte dRow = ref Unsafe.Add(ref dstBase, (topDown ? sy : height - 1 - sy) * dstStride);
            for (int x = 0; x < width; x++)
            {
                int bo = x << 2;
                byte b = Unsafe.Add(ref sRow, bo);
                byte g = Unsafe.Add(ref sRow, bo + 1);
                byte r = Unsafe.Add(ref sRow, bo + 2);
                byte a = Unsafe.Add(ref sRow, bo + 3);
                if (a != 0) anyNonZeroAlpha = true;
                if (a < 255) hasNonOpaqueAlpha = true;
                Unsafe.Add(ref dRow, bo) = r;
                Unsafe.Add(ref dRow, bo + 1) = g;
                Unsafe.Add(ref dRow, bo + 2) = b;
                Unsafe.Add(ref dRow, bo + 3) = a;
            }
        }

        if (!anyNonZeroAlpha)
        {
            int totalBytes = checked(width * height * 4);
            for (int i = 3; i < totalBytes; i += 4) rgba[i] = 255;
            hasNonOpaqueAlpha = false;
        }

        return hasNonOpaqueAlpha;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool DecodeBgra32RowsVector128(
        ref byte srcBase, ref byte dstBase, int pixelOffset, int stride, int dstStride,
        int width, int height, bool topDown)
    {
        bool anyNonZeroAlpha = false;
        bool hasNonOpaqueAlpha = false;
        Vector128<byte> shuf = Vector128.Create(
            (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
        Vector128<byte> orAlpha = Vector128<byte>.Zero;
        Vector128<byte> andAlpha = Vector128.Create((byte)0xFF);
        Vector128<uint> alphaOnlyMask = Vector128.Create(0xFF000000u);
        Vector128<uint> rgbMask = Vector128.Create(0x00FFFFFFu);
        Vector128<uint> allFF = Vector128.Create(0xFFFFFFFFu);

        int simdEnd = width - 3;
        for (int sy = 0; sy < height; sy++)
        {
            ref byte sRow = ref Unsafe.Add(ref srcBase, pixelOffset + (sy * stride));
            ref byte dRow = ref Unsafe.Add(ref dstBase, (topDown ? sy : height - 1 - sy) * dstStride);
            int x = 0;

            if (Ssse3.IsSupported)
            {
                for (; x < simdEnd; x += 4)
                {
                    int bo = x << 2;
                    Vector128<byte> sw = Ssse3.Shuffle(Vector128.LoadUnsafe(ref Unsafe.Add(ref sRow, bo)), shuf);
                    orAlpha = Sse2.Or(orAlpha, sw);
                    andAlpha = Sse2.And(andAlpha, sw);
                    sw.StoreUnsafe(ref Unsafe.Add(ref dRow, bo));
                }
            }
            else
            {
                for (; x < simdEnd; x += 4)
                {
                    int bo = x << 2;
                    Vector128<byte> sw = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref Unsafe.Add(ref sRow, bo)), shuf);
                    orAlpha |= sw;
                    andAlpha &= sw;
                    sw.StoreUnsafe(ref Unsafe.Add(ref dRow, bo));
                }
            }

            for (; x < width; x++)
            {
                int bo = x << 2;
                byte b = Unsafe.Add(ref sRow, bo);
                byte g = Unsafe.Add(ref sRow, bo + 1);
                byte r = Unsafe.Add(ref sRow, bo + 2);
                byte a = Unsafe.Add(ref sRow, bo + 3);
                if (a != 0) anyNonZeroAlpha = true;
                if (a < 255) hasNonOpaqueAlpha = true;
                Unsafe.Add(ref dRow, bo) = r;
                Unsafe.Add(ref dRow, bo + 1) = g;
                Unsafe.Add(ref dRow, bo + 2) = b;
                Unsafe.Add(ref dRow, bo + 3) = a;
            }
        }

        if (!Vector128.EqualsAll(orAlpha.AsUInt32() & alphaOnlyMask, Vector128<uint>.Zero))
            anyNonZeroAlpha = true;
        if (!Vector128.EqualsAll(andAlpha.AsUInt32() | rgbMask, allFF))
            hasNonOpaqueAlpha = true;

        if (!anyNonZeroAlpha)
        {
            int totalBytes = checked(width * height * 4);
            int b = 0;
            for (; b <= totalBytes - 16; b += 16)
            {
                ref byte p = ref Unsafe.Add(ref dstBase, b);
                (Vector128.LoadUnsafe(ref p).AsUInt32() | alphaOnlyMask).AsByte().StoreUnsafe(ref p);
            }
            for (; b + 3 < totalBytes; b += 4) Unsafe.Add(ref dstBase, b + 3) = 255;
            hasNonOpaqueAlpha = false;
        }

        return hasNonOpaqueAlpha;
    }

    private static bool TryDecodeIndexed(
        ReadOnlySpan<byte> data, int pixelOffset, int dibSize, int width, int height,
        bool topDown, ushort bpp, int compression, int colorsUsed, [NotNullWhen(true)] out RgbaImage? image)
    {
        image = null;
        int palStart = 14 + dibSize;
        int palEntrySize = dibSize == 12 ? 3 : 4;
        int palCount = colorsUsed > 0 ? Math.Min(colorsUsed, 1 << bpp) : (1 << bpp);
        if (dibSize < 12 || (long)palStart + ((long)palCount * palEntrySize) > data.Length || pixelOffset < palStart) return false;

        byte[] rgba = new byte[checked(width * height * 4)];

        if (compression == BiRgb)
        {
            int stride = (((width * bpp) + 31) / 32) * 4;
            if ((long)pixelOffset + ((long)stride * height) > data.Length) return false;
            int mask = (1 << bpp) - 1;
            int perByte = 8 / bpp;
            for (int sy = 0; sy < height; sy++)
            {
                int rowOff = pixelOffset + (sy * stride);
                for (int x = 0; x < width; x++)
                {
                    int b = data[rowOff + (x / perByte)];
                    int shift = (perByte - 1 - (x % perByte)) * bpp;
                    SetPalPixel(rgba, data, palStart, palEntrySize, palCount, width, height, topDown, x, sy, (b >> shift) & mask);
                }
            }
        }
        else
        {
            for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
            int pos = pixelOffset;
            int x = 0, y = 0;
            while (pos + 1 < data.Length && y < height)
            {
                byte count = data[pos++];
                byte val = data[pos++];
                if (count > 0)
                {
                    for (int i = 0; i < count; i++)
                    {
                        int idx = compression == BiRle4 ? ((i & 1) == 0 ? val >> 4 : val & 0x0F) : val;
                        SetPalPixel(rgba, data, palStart, palEntrySize, palCount, width, height, topDown, x++, y, idx);
                    }
                }
                else
                {
                    if (val == 0) { x = 0; y++; }
                    else if (val == 1) break;
                    else if (val == 2)
                    {
                        if (pos + 2 > data.Length) break;
                        x += data[pos++];
                        y += data[pos++];
                    }
                    else
                    {
                        int runLen = val;
                        int bytesRead = compression == BiRle4 ? (runLen + 1) / 2 : runLen;
                        if (pos + bytesRead > data.Length) break;
                        for (int i = 0; i < runLen; i++)
                        {
                            int idx = compression == BiRle4
                                ? ((i & 1) == 0 ? data[pos + (i / 2)] >> 4 : data[pos + (i / 2)] & 0x0F)
                                : data[pos + i];
                            SetPalPixel(rgba, data, palStart, palEntrySize, palCount, width, height, topDown, x++, y, idx);
                        }
                        pos += (bytesRead + 1) & ~1;
                    }
                }
            }
        }

        image = new RgbaImage(width, height, rgba, hasNonOpaqueAlpha: false);
        return true;
    }

    private static void SetPalPixel(
        byte[] rgba, ReadOnlySpan<byte> data, int palStart, int palEntrySize, int palCount,
        int width, int height, bool topDown, int x, int y, int idx)
    {
        if ((uint)x >= (uint)width || (uint)y >= (uint)height) return;
        if (idx < 0 || idx >= palCount) idx = 0;
        int po = palStart + (idx * palEntrySize);
        int dstY = topDown ? y : height - 1 - y;
        int di = ((dstY * width) + x) * 4;
        RgbaImage.SetRgba(rgba, di, data[po + 2], data[po + 1], data[po], 255);
    }

    private static bool IsContiguousMask(uint mask)
    {
        if (mask == 0) return true;
        uint shifted = mask >> BitOperations.TrailingZeroCount(mask);
        return (shifted & (shifted + 1u)) == 0;
    }

    private static byte ExtractScaledChannel(uint pixel, uint mask, int shift, int bits, byte zeroMaskDefault)
    {
        if (mask == 0 || bits <= 0) return zeroMaskDefault;
        uint raw = (pixel & mask) >> shift;
        if (bits == 8) return (byte)raw;
        ulong maxVal = bits >= 32 ? uint.MaxValue : (1ul << bits) - 1ul;
        return (byte)(((raw * 255ul) + (maxVal >> 1)) / maxVal);
    }
}
