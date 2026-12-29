using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

/// <summary>純託管零相依 Google WebP Lossless (<c>VP8L</c> / <c>VP8X</c> 含 Alpha 透明通道) 解碼器。</summary>
public static partial class WebPDecoder
{
    public static bool IsWebP(ReadOnlySpan<byte> data) =>
        data.Length >= 12 &&
        data[..4].SequenceEqual("RIFF"u8) &&
        data.Slice(8, 4).SequenceEqual("WEBP"u8);

    public static bool TryDecode(ReadOnlySpan<byte> data, [NotNullWhen(true)] out RgbaImage? image)
    {
        image = null;
        if (!IsWebP(data)) return false;

        int pos = 12;
        ReadOnlySpan<byte> pendingAlpha = default;
        while (pos + 8 <= data.Length)
        {
            ReadOnlySpan<byte> tag = data.Slice(pos, 4);
            uint chunkLen = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            int chunkStart = pos + 8;
            if ((long)chunkStart + chunkLen > data.Length) return false;

            ReadOnlySpan<byte> payload = data.Slice(chunkStart, (int)chunkLen);
            if (tag.SequenceEqual("ALPH"u8))
            {
                pendingAlpha = payload;
            }
            else if (tag.SequenceEqual("VP8L"u8))
            {
                return TryDecodeVp8LSafe(payload, out image);
            }
            else if (tag.SequenceEqual("VP8 "u8))
            {
                if (!WebPLossyVp8Decoder.TryDecode(payload, out image)) return false;
                if (!pendingAlpha.IsEmpty && !WebPAnimationDecoder.TryApplyAlphaChunk(image, pendingAlpha, out image)) return false;
                return true;
            }
            else if (tag.SequenceEqual("ANMF"u8))
            {
                if (WebPAnimationDecoder.TryDecodeAnimated(data, out AnimatedImage? anim) && anim.Frames.Count > 0)
                {
                    image = anim.Frames[0].Image;
                    return true;
                }
                return false;
            }

            int padded = (int)(chunkLen + (chunkLen & 1u));
            pos = chunkStart + padded;
        }
        return false;
    }

    internal static bool TryDecodeVp8LDirect(ReadOnlySpan<byte> vp8l, [NotNullWhen(true)] out RgbaImage? image) =>
        TryDecodeVp8LSafe(vp8l, out image);

    internal static bool TryDecodeVp8LRawImageStream(ReadOnlySpan<byte> bitstream, int width, int height, Span<uint> argbSpan)
    {
        if (width <= 0 || height <= 0 || argbSpan.Length < width * height) return false;
        try
        {
            var br = new LsbBitReader(bitstream);
            DecodeImageStreamInto(ref br, width, height, isLevel0: true, argbSpan);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static bool TryDecodeVp8LSafe(ReadOnlySpan<byte> vp8l, [NotNullWhen(true)] out RgbaImage? image)
    {
        image = null;
        try
        {
            return TryDecodeVp8L(vp8l, out image);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            image = null;
            return false;
        }
    }

    internal static bool TryDecodeInto(
        ReadOnlySpan<byte> data, byte[] dstRgba, out int width, out int height, out bool hasNonOpaqueAlpha, out string? error)
    {
        width = 0;
        height = 0;
        hasNonOpaqueAlpha = false;
        error = null;
        if (!IsWebP(data))
        {
            error = "WEBP_DECODE_FAILED: Unsupported or corrupted WebP bitstream.";
            return false;
        }

        int pos = 12;
        ReadOnlySpan<byte> pendingAlpha = default;
        while (pos + 8 <= data.Length)
        {
            ReadOnlySpan<byte> tag = data.Slice(pos, 4);
            uint chunkLen = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            int chunkStart = pos + 8;
            if ((long)chunkStart + chunkLen > data.Length)
            {
                error = "WEBP_DECODE_FAILED: Truncated WebP chunk.";
                return false;
            }

            ReadOnlySpan<byte> payload = data.Slice(chunkStart, (int)chunkLen);
            if (tag.SequenceEqual("ALPH"u8))
            {
                pendingAlpha = payload;
            }
            else if (tag.SequenceEqual("VP8L"u8))
            {
                try
                {
                    if (!TryDecodeVp8LCore(payload, dstRgba, out _, out width, out height, out hasNonOpaqueAlpha, out error))
                        return false;
                    return true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or IndexOutOfRangeException or ArgumentOutOfRangeException)
                {
                    error = $"WEBP_DECODE_FAILED: {ex.Message}";
                    return false;
                }
            }
            else if (tag.SequenceEqual("VP8 "u8))
            {
                if (pendingAlpha.IsEmpty)
                {
                    if (!WebPLossyVp8Decoder.TryDecodeInto(payload, dstRgba, out width, out height, out error))
                    {
                        error ??= "WEBP_DECODE_FAILED: Unsupported or corrupted WebP VP8 bitstream.";
                        return false;
                    }
                    hasNonOpaqueAlpha = false;
                    return true;
                }

                if (!WebPLossyVp8Decoder.TryDecode(payload, out RgbaImage? img))
                {
                    error = "WEBP_DECODE_FAILED: Unsupported or corrupted WebP VP8 bitstream.";
                    return false;
                }
                if (!WebPAnimationDecoder.TryApplyAlphaChunk(img, pendingAlpha, out img))
                {
                    error = "WEBP_DECODE_FAILED: Unsupported or corrupted WebP ALPH chunk.";
                    return false;
                }
                width = img.Width;
                height = img.Height;
                hasNonOpaqueAlpha = img.HasNonOpaqueAlpha;
                int needed = width * height * 4;
                if (dstRgba.Length < needed)
                {
                    error = $"DECODE_BUFFER_TOO_SMALL: Required {needed} bytes, got {dstRgba.Length}.";
                    return false;
                }
                img.Pixels.Slice(0, needed).CopyTo(dstRgba);
                return true;
            }
            else if (tag.SequenceEqual("ANMF"u8))
            {
                if (WebPAnimationDecoder.TryDecodeAnimated(data, out AnimatedImage? anim) && anim.Frames.Count > 0)
                {
                    RgbaImage first = anim.Frames[0].Image;
                    width = first.Width;
                    height = first.Height;
                    hasNonOpaqueAlpha = first.HasNonOpaqueAlpha;
                    int needed = width * height * 4;
                    if (dstRgba.Length < needed)
                    {
                        error = $"DECODE_BUFFER_TOO_SMALL: Required {needed} bytes, got {dstRgba.Length}.";
                        return false;
                    }
                    first.Pixels.Slice(0, needed).CopyTo(dstRgba);
                    return true;
                }
                error = "WEBP_DECODE_FAILED: Unsupported or corrupted animated WebP.";
                return false;
            }

            int padded = (int)(chunkLen + (chunkLen & 1u));
            pos = chunkStart + padded;
        }
        error = "WEBP_DECODE_FAILED: Missing VP8/VP8L chunk.";
        return false;
    }

    private static bool TryDecodeVp8L(ReadOnlySpan<byte> vp8l, [NotNullWhen(true)] out RgbaImage? image) =>
        TryDecodeVp8LCore(vp8l, reusableRgba: null, out image, out _, out _, out _, out _);

    private static bool TryDecodeVp8LCore(
        ReadOnlySpan<byte> vp8l, byte[]? reusableRgba,
        out RgbaImage? image, out int width, out int height, out bool hasNonOpaqueAlpha, out string? error)
    {
        image = null;
        width = 0;
        height = 0;
        hasNonOpaqueAlpha = false;
        error = "WEBP_DECODE_FAILED: Invalid VP8L header.";
        if (vp8l.Length < 5 || vp8l[0] != 0x2F) return false;

        var br = new LsbBitReader(vp8l[1..]);
        width = br.ReadBits(14) + 1;
        height = br.ReadBits(14) + 1;
        bool alphaUsed = br.ReadBits(1) == 1;
        int version = br.ReadBits(3);
        if (version != 0 || width <= 0 || height <= 0 || (long)width * height > RgbaImage.MaxPixelCount)
            return false;

        int pixelCount = width * height;
        int byteCount = pixelCount * 4;
        if (reusableRgba is not null && reusableRgba.Length < byteCount)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {byteCount} bytes, got {reusableRgba.Length}.";
            return false;
        }
        byte[] rgba = reusableRgba ?? GC.AllocateUninitializedArray<byte>(byteCount);
        Span<uint> argbSpan = MemoryMarshal.Cast<byte, uint>(rgba.AsSpan(0, byteCount));
        DecodeImageStreamInto(ref br, width, height, isLevel0: true, argbSpan);

        hasNonOpaqueAlpha = ConvertArgbU32ToRgbaInPlace(rgba, pixelCount, alphaUsed);
        image = reusableRgba is null ? new RgbaImage(width, height, rgba, hasNonOpaqueAlpha) : null;
        error = null;
        return true;
    }

    internal static bool ConvertArgbU32ToRgbaInPlace(byte[] rgba, int pixelCount, bool alphaUsed)
    {
        if (pixelCount <= 0) return false;
        ref byte dataRef = ref MemoryMarshal.GetArrayDataReference(rgba);
        int i = 0;
        bool hasNonOpaqueAlpha = false;

        if (BitConverter.IsLittleEndian && Avx512BW.IsSupported && pixelCount >= 16)
        {
            Vector512<byte> shuf = Vector512.Create(
                (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
            Vector512<byte> alphaMask = Vector512.Create(0xFF000000u).AsByte();
            Vector512<uint> andAlpha = Vector512.Create(0xFF000000u);
            int simdEnd = pixelCount - 15;

            if (!alphaUsed)
            {
                for (; i < simdEnd; i += 16)
                {
                    ref byte p = ref Unsafe.Add(ref dataRef, i << 2);
                    Avx512F.Or(Avx512BW.Shuffle(Vector512.LoadUnsafe(ref p), shuf).AsUInt32(), alphaMask.AsUInt32()).AsByte().StoreUnsafe(ref p);
                }
            }
            else
            {
                for (; i < simdEnd; i += 16)
                {
                    ref byte p = ref Unsafe.Add(ref dataRef, i << 2);
                    Vector512<byte> sw = Avx512BW.Shuffle(Vector512.LoadUnsafe(ref p), shuf);
                    andAlpha = Avx512F.And(andAlpha, sw.AsUInt32());
                    sw.StoreUnsafe(ref p);
                }
                if (Avx512F.Or(andAlpha, Vector512.Create(0x00FFFFFFu)) != Vector512.Create(0xFFFFFFFFu))
                    hasNonOpaqueAlpha = true;
            }
        }

        if (BitConverter.IsLittleEndian && Avx2.IsSupported && pixelCount - i >= 8)
        {
            Vector256<byte> shuf = Vector256.Create(
                (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
            Vector256<byte> alphaMask = Vector256.Create(0xFF000000u).AsByte();
            Vector256<byte> andAlpha = Vector256.Create((byte)0xFF);
            int simdEnd = pixelCount - 7;

            if (!alphaUsed)
            {
                for (; i < simdEnd; i += 8)
                {
                    ref byte p = ref Unsafe.Add(ref dataRef, i << 2);
                    Vector256<byte> v = Vector256.LoadUnsafe(ref p);
                    Avx2.Or(Avx2.Shuffle(v, shuf), alphaMask).StoreUnsafe(ref p);
                }
            }
            else
            {
                for (; i < simdEnd; i += 8)
                {
                    ref byte p = ref Unsafe.Add(ref dataRef, i << 2);
                    Vector256<byte> v = Vector256.LoadUnsafe(ref p);
                    Vector256<byte> sw = Avx2.Shuffle(v, shuf);
                    andAlpha = Avx2.And(andAlpha, sw);
                    sw.StoreUnsafe(ref p);
                }
                Vector256<byte> check = Avx2.CompareEqual(Avx2.Or(andAlpha, Vector256.Create(0x00FFFFFFu).AsByte()), Vector256.Create((byte)0xFF));
                hasNonOpaqueAlpha |= Avx2.MoveMask(check) != -1;
            }
        }

        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && pixelCount - i >= 4)
        {
            hasNonOpaqueAlpha |= ConvertArgbU32ToRgbaVector128Tail(ref dataRef, ref i, pixelCount, alphaUsed);
        }

        ref uint u32Ref = ref Unsafe.As<byte, uint>(ref dataRef);
        for (; i < pixelCount; i++)
        {
            uint p = Unsafe.Add(ref u32Ref, i);
            byte a = alphaUsed ? (byte)(p >> 24) : (byte)255;
            if (a < 255) hasNonOpaqueAlpha = true;
            int di = i << 2;
            Unsafe.Add(ref dataRef, di) = (byte)(p >> 16);
            Unsafe.Add(ref dataRef, di + 1) = (byte)(p >> 8);
            Unsafe.Add(ref dataRef, di + 2) = (byte)p;
            Unsafe.Add(ref dataRef, di + 3) = a;
        }

        return hasNonOpaqueAlpha;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ConvertArgbU32ToRgbaVector128Tail(ref byte dataRef, ref int i, int pixelCount, bool alphaUsed)
    {
        Vector128<byte> shuf = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
        Vector128<uint> alphaMask = Vector128.Create(0xFF000000u);
        Vector128<uint> agMask = Vector128.Create(0xFF00FF00u);
        Vector128<uint> rMask = Vector128.Create(0x00FF0000u);
        Vector128<uint> bMask = Vector128.Create(0x000000FFu);
        Vector128<uint> andAlpha = alphaMask;
        int simdEnd = pixelCount - 3;

        if (!alphaUsed)
        {
            for (; i < simdEnd; i += 4)
            {
                ref byte p = ref Unsafe.Add(ref dataRef, i << 2);
                Vector128<byte> v = Vector128.LoadUnsafe(ref p);
                Vector128<uint> sw = (!Sse2.IsSupported || Ssse3.IsSupported)
                    ? Vector128.ShuffleNative(v, shuf).AsUInt32()
                    : ((v.AsUInt32() & agMask) | ((v.AsUInt32() & rMask) >>> 16) | ((v.AsUInt32() & bMask) << 16));
                (sw | alphaMask).AsByte().StoreUnsafe(ref p);
            }
            return false;
        }

        for (; i < simdEnd; i += 4)
        {
            ref byte p = ref Unsafe.Add(ref dataRef, i << 2);
            Vector128<byte> v = Vector128.LoadUnsafe(ref p);
            Vector128<uint> sw = (!Sse2.IsSupported || Ssse3.IsSupported)
                ? Vector128.ShuffleNative(v, shuf).AsUInt32()
                : ((v.AsUInt32() & agMask) | ((v.AsUInt32() & rMask) >>> 16) | ((v.AsUInt32() & bMask) << 16));
            andAlpha &= sw;
            sw.AsByte().StoreUnsafe(ref p);
        }
        return !Vector128.EqualsAll(andAlpha | Vector128.Create(0x00FFFFFFu), Vector128.Create(0xFFFFFFFFu));
    }

    private enum Vp8LTransformKind : byte { Predictor = 0, Color = 1, SubtractGreen = 2, ColorIndexing = 3 }

    private readonly struct Vp8LTransform
    {
        public readonly Vp8LTransformKind Kind;
        public readonly int SizeBits;
        public readonly int OriginalWidth;
        public readonly uint[]? PooledData;
        public readonly int DataLength;

        public Vp8LTransform(Vp8LTransformKind kind, int sizeBits, int originalWidth, uint[]? pooledData, int dataLength)
        {
            Kind = kind;
            SizeBits = sizeBits;
            OriginalWidth = originalWidth;
            PooledData = pooledData;
            DataLength = dataLength;
        }
    }

    private static void DecodeImageStreamInto(ref LsbBitReader br, int width, int height, bool isLevel0, Span<uint> output)
    {
        int curW = width;
        Vp8LTransform[]? transformsArr = null;
        int transformCount = 0;

        uint[]? colorCachePooled = null;
        uint[]? huffmanImagePooled = null;
        HuffGroup[]? groupsPooled = null;
        var huffArena = default(HuffArena);

        try
        {
            if (isLevel0)
            {
                while (br.ReadBits(1) == 1)
                {
                    transformsArr ??= new Vp8LTransform[4];
                    if (transformCount >= transformsArr.Length)
                        Array.Resize(ref transformsArr, transformsArr.Length * 2);

                    var kind = (Vp8LTransformKind)br.ReadBits(2);
                    switch (kind)
                    {
                        case Vp8LTransformKind.Predictor:
                        case Vp8LTransformKind.Color:
                        {
                            int bits = br.ReadBits(3) + 2;
                            int bw = DivCeilShift(curW, bits);
                            int bh = DivCeilShift(height, bits);
                            int len = bw * bh;
                            uint[] tBuf = ArrayPool<uint>.Shared.Rent(len);
                            try
                            {
                                DecodeImageStreamInto(ref br, bw, bh, isLevel0: false, tBuf.AsSpan(0, len));
                            }
                            catch
                            {
                                ArrayPool<uint>.Shared.Return(tBuf);
                                throw;
                            }
                            transformsArr[transformCount++] = new Vp8LTransform(kind, bits, curW, tBuf, len);
                            break;
                        }
                        case Vp8LTransformKind.SubtractGreen:
                            transformsArr[transformCount++] = new Vp8LTransform(kind, 0, curW, null, 0);
                            break;
                        case Vp8LTransformKind.ColorIndexing:
                        {
                            int paletteSize = br.ReadBits(8) + 1;
                            uint[] palBuf = ArrayPool<uint>.Shared.Rent(paletteSize);
                            try
                            {
                                DecodeImageStreamInto(ref br, paletteSize, 1, isLevel0: false, palBuf.AsSpan(0, paletteSize));
                            }
                            catch
                            {
                                ArrayPool<uint>.Shared.Return(palBuf);
                                throw;
                            }
                            for (int i = 1; i < paletteSize; i++) palBuf[i] = AddArgb(palBuf[i], palBuf[i - 1]);
                            int wBits = paletteSize <= 2 ? 3 : paletteSize <= 4 ? 2 : paletteSize <= 16 ? 1 : 0;
                            int origW = curW;
                            curW = DivCeilShift(curW, wBits);
                            transformsArr[transformCount++] = new Vp8LTransform(kind, wBits, origW, palBuf, paletteSize);
                            break;
                        }
                    }
                }
            }

            int colorCacheBits = 0;
            int colorCacheLen = 0;
            if (br.ReadBits(1) == 1)
            {
                colorCacheBits = br.ReadBits(4);
                if (colorCacheBits is < 1 or > 11) throw new InvalidOperationException("Invalid VP8L color cache bits.");
                colorCacheLen = 1 << colorCacheBits;
                colorCachePooled = ArrayPool<uint>.Shared.Rent(colorCacheLen);
                colorCachePooled.AsSpan(0, colorCacheLen).Clear();
            }

            int huffmanBits = 0, huffMaskWidth = 0, numGroups = 1;
            int huffmanImageLen = 0;
            if (isLevel0 && br.ReadBits(1) == 1)
            {
                huffmanBits = br.ReadBits(3) + 2;
                huffMaskWidth = DivCeilShift(curW, huffmanBits);
                int huffH = DivCeilShift(height, huffmanBits);
                huffmanImageLen = huffMaskWidth * huffH;
                huffmanImagePooled = ArrayPool<uint>.Shared.Rent(huffmanImageLen);
                DecodeImageStreamInto(ref br, huffMaskWidth, huffH, isLevel0: false, huffmanImagePooled.AsSpan(0, huffmanImageLen));
                int maxMeta = 0;
                for (int i = 0; i < huffmanImageLen; i++)
                {
                    int idx = (int)((huffmanImagePooled[i] >> 8) & 0xFFFFu);
                    if (idx > maxMeta) maxMeta = idx;
                }
                numGroups = maxMeta + 1;
            }

            int greenRootBits = numGroups <= 64 ? 10 : 9;
            int colorRootBits = numGroups <= 64 ? 9 : 8;
            huffArena = new HuffArena(Math.Clamp(numGroups * 2048, 4096, 262144));
            groupsPooled = ArrayPool<HuffGroup>.Shared.Rent(numGroups);
            int greenAlphabetSize = 256 + 24 + colorCacheLen;
            for (int g = 0; g < numGroups; g++)
            {
                HuffTable gt = ReadHuffmanTree(ref br, ref huffArena, greenAlphabetSize, greenRootBits);
                HuffTable rt = ReadHuffmanTree(ref br, ref huffArena, 256, colorRootBits);
                HuffTable bt = ReadHuffmanTree(ref br, ref huffArena, 256, colorRootBits);
                HuffTable at = ReadHuffmanTree(ref br, ref huffArena, 256, colorRootBits);
                HuffTable dt = ReadHuffmanTree(ref br, ref huffArena, 40, colorRootBits);
                groupsPooled[g] = new HuffGroup(gt, rt, bt, at, dt);
            }

            int totalPixels = curW * height;
            Span<uint> pixels = output.Slice(0, totalPixels);
            PackedHuffArena packedArena = isLevel0 && totalPixels >= 256
                ? PackedHuffArena.Build(huffArena.Buffer, groupsPooled, numGroups)
                : default;
            try
            {
                DecodePixelLoop(
                    ref br, pixels, curW, totalPixels,
                    huffArena.Buffer, packedArena.Buffer, groupsPooled, numGroups,
                    huffmanImagePooled, huffmanBits, huffMaskWidth,
                    colorCachePooled, colorCacheBits, colorCacheLen);
            }
            finally
            {
                packedArena.Dispose();
            }

            if (transformsArr is not null)
            {
                for (int t = transformCount - 1; t >= 0; t--)
                {
                    ref readonly Vp8LTransform tr = ref transformsArr[t];
                    switch (tr.Kind)
                    {
                        case Vp8LTransformKind.ColorIndexing:
                            ApplyInverseColorIndexingInPlace(
                                output.Slice(0, tr.OriginalWidth * height),
                                curW, height, tr.OriginalWidth, tr.SizeBits,
                                tr.PooledData.AsSpan(0, tr.DataLength));
                            curW = tr.OriginalWidth;
                            break;
                        case Vp8LTransformKind.SubtractGreen:
                            ApplyInverseSubtractGreen(output.Slice(0, curW * height));
                            break;
                        case Vp8LTransformKind.Color:
                            ApplyInverseColorTransform(output.Slice(0, curW * height), curW, height, tr.SizeBits, tr.PooledData.AsSpan(0, tr.DataLength));
                            break;
                        case Vp8LTransformKind.Predictor:
                            ApplyInversePredictorTransform(output.Slice(0, curW * height), curW, height, tr.SizeBits, tr.PooledData.AsSpan(0, tr.DataLength));
                            break;
                    }
                }
            }
        }
        finally
        {
            huffArena.Dispose();
            if (groupsPooled is not null) ArrayPool<HuffGroup>.Shared.Return(groupsPooled);
            if (huffmanImagePooled is not null) ArrayPool<uint>.Shared.Return(huffmanImagePooled);
            if (colorCachePooled is not null) ArrayPool<uint>.Shared.Return(colorCachePooled);
            if (transformsArr is not null)
            {
                for (int i = 0; i < transformCount; i++)
                {
                    if (transformsArr[i].PooledData is not null)
                        ArrayPool<uint>.Shared.Return(transformsArr[i].PooledData!);
                }
            }
        }
    }

}
