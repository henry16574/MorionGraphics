using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

/// <summary>
/// 純託管零相依 RFC 9649 WebP Lossless (<c>VP8L</c>) 壓縮編碼器：
/// 支援 ColorIndexing 調色盤、SubtractGreen、Predictor 預測變換、Hash-Chain LZ77 + 2D 距離碼、
/// Color Cache 與 ≤15-bit Canonical Huffman（Simple 1/2 符號與 Normal RLE 16/17/18）。
/// </summary>
internal static class WebPLosslessEncoder
{
    private static readonly int[] CodeLengthCodeOrder = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
    private static readonly int[] CandidatePredictors = [0, 1, 2, 3, 4, 7, 11, 12];

    private const int MinMatch = 2;
    private const int MaxMatch = 4096;
    private const int HashBits = 15;
    private const int HashSize = 1 << HashBits;
    private const int MaxChain = 12;

    private static readonly (sbyte Dx, sbyte Dy)[] DistanceMap =
    [
        (0,1),(1,0),(1,1),(-1,1),(0,2),(2,0),(1,2),(-1,2),(2,1),(-2,1),(2,2),(-2,2),(0,3),(3,0),(1,3),(-1,3),(3,1),(-3,1),(2,3),(-2,3),
        (3,2),(-3,2),(0,4),(4,0),(1,4),(-1,4),(4,1),(-4,1),(3,3),(-3,3),(2,4),(-2,4),(4,2),(-4,2),(0,5),(3,4),(-3,4),(4,3),(-4,3),(5,0),
        (1,5),(-1,5),(5,1),(-5,1),(2,5),(-2,5),(5,2),(-5,2),(4,4),(-4,4),(3,5),(-3,5),(5,3),(-5,3),(0,6),(6,0),(1,6),(-1,6),(6,1),(-6,1),
        (2,6),(-2,6),(6,2),(-6,2),(4,5),(-4,5),(5,4),(-5,4),(3,6),(-3,6),(6,3),(-6,3),(0,7),(7,0),(1,7),(-1,7),(5,5),(-5,5),(7,1),(-7,1),
        (4,6),(-4,6),(6,4),(-6,4),(2,7),(-2,7),(7,2),(-7,2),(3,7),(-3,7),(7,3),(-7,3),(5,6),(-5,6),(6,5),(-6,5),(8,0),(4,7),(-4,7),(7,4),
        (-7,4),(8,1),(8,2),(6,6),(-6,6),(8,3),(5,7),(-5,7),(7,5),(-7,5),(8,4),(6,7),(-6,7),(7,6),(-7,6),(8,5),(7,7),(-7,7),(8,6),(8,7)
    ];

    private static readonly byte[] ReverseDistLut = BuildReverseDistanceLut();

    private static byte[] BuildReverseDistanceLut()
    {
        var lut = new byte[17 * 9];
        for (int i = 0; i < DistanceMap.Length; i++)
        {
            (sbyte dx, sbyte dy) = DistanceMap[i];
            int idx = (dy * 17) + (dx + 8);
            if ((uint)idx < (uint)lut.Length && lut[idx] == 0)
                lut[idx] = (byte)(i + 1);
        }
        return lut;
    }

    public static byte[] EncodeRiff(ReadOnlySpan<byte> rgbaBytes, int width, int height) =>
        WrapVp8LRiff(EncodeVp8LPayload(rgbaBytes, width, height, includeHeader: true, out _));

    public static bool TryEncodeRiffInto(
        ReadOnlySpan<byte> rgbaBytes, int width, int height, Span<byte> destination, out int bytesWritten) =>
        TryWrapVp8LRiffInto(EncodeVp8LPayload(rgbaBytes, width, height, includeHeader: true, out _), destination, out bytesWritten);

    internal static bool TryWrapVp8LRiffInto(ReadOnlySpan<byte> vp8lPayload, Span<byte> destination, out int bytesWritten)
    {
        int chunkLen = vp8lPayload.Length;
        int paddedLen = chunkLen + (chunkLen & 1);
        int totalLen = 20 + paddedLen;
        if (destination.Length < totalLen) { bytesWritten = 0; return false; }
        "RIFF"u8.CopyTo(destination.Slice(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(4, 4), (uint)(12 + paddedLen));
        "WEBP"u8.CopyTo(destination.Slice(8, 4));
        "VP8L"u8.CopyTo(destination.Slice(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(16, 4), (uint)chunkLen);
        vp8lPayload.CopyTo(destination.Slice(20));
        if ((chunkLen & 1) != 0) destination[totalLen - 1] = 0;
        bytesWritten = totalLen;
        return true;
    }

    internal static byte[] WrapVp8LRiff(byte[] vp8lPayload)
    {
        byte[] riff = new byte[20 + vp8lPayload.Length + (vp8lPayload.Length & 1)];
        _ = TryWrapVp8LRiffInto(vp8lPayload, riff, out _);
        return riff;
    }

    /// <summary>
    /// 編碼 RGBA8 為 VP8L 位元流。
    /// 當 <paramref name="includeHeader"/> 為 <c>true</c> 時，包含 5-byte <c>0x2F</c> 簽章與標頭（供 <c>VP8L</c> / <c>ANMF</c> 使用）；
    /// 當為 <c>false</c> 時，僅輸出純影像位元流（供 <c>ALPH</c> compression=1 區塊使用）。
    /// </summary>
    internal static byte[] EncodeVp8LPayload(ReadOnlySpan<byte> rgbaBytes, int width, int height, bool includeHeader, out bool hasAlpha)
    {
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
            throw new ArgumentOutOfRangeException(nameof(width), "WebP dimensions must be between 1 and 16384.");
        if (rgbaBytes.Length < checked(width * height * 4))
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgbaBytes));

        int count = width * height;
        uint[] argb = ArrayPool<uint>.Shared.Rent(count);
        try
        {
            hasAlpha = ConvertRgbaToArgbSimd(rgbaBytes, argb, count);
            uint[] argbSlice = argb;
            bool runParallel = MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread && count >= 4096 && Environment.ProcessorCount > 1;

            byte[]? candA = null, candB = null, candC = null, candD = null, candD2 = null, candE = null;
            uint[]? palette = count >= 4 ? TryBuildPalette(argbSlice.AsSpan(0, count), 256) : null;
            bool doPred = width >= 4 && height >= 4;

            if (runParallel)
            {
                // Copy exact slice length so candidate methods using .Length stay bounded to count.
                uint[] exactArgb = argb.AsSpan(0, count).ToArray();
                bool hasAlphaLocal = hasAlpha;
                var actions = new List<Action>(5)
                {
                    () => candA = EncodeCandidate(exactArgb, width, height, includeHeader, hasAlphaLocal,
                        usePalette: false, palette: null, useSubtractGreen: false, usePredictor: false, ccBits: count >= 64 ? 4 : 0)
                };
                if (count >= 64)
                    actions.Add(() => candB = EncodeCandidate(exactArgb, width, height, includeHeader, hasAlphaLocal,
                        usePalette: false, palette: null, useSubtractGreen: false, usePredictor: false, ccBits: 0));
                if (palette is not null)
                    actions.Add(() => candC = EncodeCandidate(exactArgb, width, height, includeHeader, hasAlphaLocal,
                        usePalette: true, palette: palette, useSubtractGreen: false, usePredictor: false, ccBits: 0));
                if (doPred)
                {
                    actions.Add(() => candD = EncodeCandidate(exactArgb, width, height, includeHeader, hasAlphaLocal,
                        usePalette: false, palette: null, useSubtractGreen: true, usePredictor: true, ccBits: 0));
                    if (count >= 128)
                        actions.Add(() => candD2 = EncodeCandidate(exactArgb, width, height, includeHeader, hasAlphaLocal,
                            usePalette: false, palette: null, useSubtractGreen: true, usePredictor: true, ccBits: 5));
                    if (!includeHeader)
                        actions.Add(() => candE = EncodeCandidate(exactArgb, width, height, includeHeader, hasAlphaLocal,
                            usePalette: false, palette: null, useSubtractGreen: false, usePredictor: true, ccBits: 0));
                }
                Parallel.Invoke([.. actions]);
            }
            else
            {
                uint[] exactArgb = argb.AsSpan(0, count).ToArray();
                candA = EncodeCandidate(exactArgb, width, height, includeHeader, hasAlpha,
                    usePalette: false, palette: null, useSubtractGreen: false, usePredictor: false, ccBits: count >= 64 ? 4 : 0);
                if (count >= 64)
                    candB = EncodeCandidate(exactArgb, width, height, includeHeader, hasAlpha,
                        usePalette: false, palette: null, useSubtractGreen: false, usePredictor: false, ccBits: 0);
                if (palette is not null)
                    candC = EncodeCandidate(exactArgb, width, height, includeHeader, hasAlpha,
                        usePalette: true, palette: palette, useSubtractGreen: false, usePredictor: false, ccBits: 0);
                if (doPred)
                {
                    candD = EncodeCandidate(exactArgb, width, height, includeHeader, hasAlpha,
                        usePalette: false, palette: null, useSubtractGreen: true, usePredictor: true, ccBits: 0);
                    if (count >= 128)
                        candD2 = EncodeCandidate(exactArgb, width, height, includeHeader, hasAlpha,
                            usePalette: false, palette: null, useSubtractGreen: true, usePredictor: true, ccBits: 5);
                    if (!includeHeader)
                        candE = EncodeCandidate(exactArgb, width, height, includeHeader, hasAlpha,
                            usePalette: false, palette: null, useSubtractGreen: false, usePredictor: true, ccBits: 0);
                }
            }

            byte[] best = candA!;
            if (candB is not null && candB.Length < best.Length) best = candB;
            if (candC is not null && candC.Length < best.Length) best = candC;
            if (candD is not null && candD.Length < best.Length) best = candD;
            if (candD2 is not null && candD2.Length < best.Length) best = candD2;
            if (candE is not null && candE.Length < best.Length) best = candE;
            return best;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(argb);
        }
    }

    private static bool ConvertRgbaToArgbSimd(ReadOnlySpan<byte> rgbaBytes, uint[] dstArgb, int count)
    {
        bool hasAlpha = false;
        ref byte srcRef = ref MemoryMarshal.GetReference(rgbaBytes);
        ref uint dstRef = ref MemoryMarshal.GetArrayDataReference(dstArgb);
        int i = 0;
        if (Avx2.IsSupported && count >= 8)
        {
            Vector256<byte> swizzle = Vector256.Create(
                (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
            Vector256<uint> vAlphaAnd = Vector256.Create(0xFF000000u);
            for (; i + 8 <= count; i += 8)
            {
                Vector256<byte> v = Avx2.Shuffle(Vector256.LoadUnsafe(ref Unsafe.Add(ref srcRef, i * 4)), swizzle);
                vAlphaAnd = Avx2.And(vAlphaAnd, v.AsUInt32());
                v.AsUInt32().StoreUnsafe(ref dstRef, (nuint)i);
            }
            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(vAlphaAnd, Vector256.Create(0x00FFFFFFu)).AsByte(), Vector256.Create((byte)0xFF))) != -1)
                hasAlpha = true;
        }
        for (; i < count; i++)
        {
            int o = i * 4;
            uint a = Unsafe.Add(ref srcRef, o + 3);
            if (a != 255) hasAlpha = true;
            Unsafe.Add(ref dstRef, i) = (a << 24) | ((uint)Unsafe.Add(ref srcRef, o) << 16) | ((uint)Unsafe.Add(ref srcRef, o + 1) << 8) | Unsafe.Add(ref srcRef, o + 2);
        }
        return hasAlpha;
    }

    private static uint[]? TryBuildPalette(ReadOnlySpan<uint> argb, int maxColors)
    {
        var set = new HashSet<uint>(Math.Min(maxColors + 1, 257));
        for (int i = 0; i < argb.Length; i++)
        {
            if (set.Add(argb[i]) && set.Count > maxColors)
                return null;
        }
        uint[] palette = [.. set];
        Array.Sort(palette);
        return palette;
    }

    private static byte[] EncodeCandidate(
        uint[] srcArgb,
        int width,
        int height,
        bool includeHeader,
        bool hasAlpha,
        bool usePalette,
        uint[]? palette,
        bool useSubtractGreen,
        bool usePredictor,
        int ccBits)
    {
        var bw = new LsbBitWriter(Math.Max(64, srcArgb.Length));
        if (includeHeader)
        {
            bw.WriteBits(0x2F, 8);
            bw.WriteBits(width - 1, 14);
            bw.WriteBits(height - 1, 14);
            bw.WriteBits(hasAlpha ? 1 : 0, 1);
            bw.WriteBits(0, 3); // version = 0
        }

        uint[] work = srcArgb;
        int curW = width;

        if (usePalette && palette is not null)
        {
            bw.WriteBits(1, 1); // transform present
            bw.WriteBits(3, 2); // ColorIndexing
            bw.WriteBits(palette.Length - 1, 8);

            uint[] palDeltas = new uint[palette.Length];
            palDeltas[0] = palette[0];
            for (int i = 1; i < palette.Length; i++)
                palDeltas[i] = SubArgb(palette[i], palette[i - 1]);

            EncodeImageStream(ref bw, palDeltas, palette.Length, 1, isLevel0: false, ccBits: 0);

            var map = new Dictionary<uint, int>(palette.Length);
            for (int i = 0; i < palette.Length; i++) map[palette[i]] = i;

            int wBits = palette.Length <= 2 ? 3 : palette.Length <= 4 ? 2 : palette.Length <= 16 ? 1 : 0;
            int packedW = wBits == 0 ? width : (width + (1 << wBits) - 1) >> wBits;
            work = new uint[packedW * height];
            if (wBits == 0)
            {
                for (int i = 0; i < srcArgb.Length; i++)
                    work[i] = 0xFF000000u | ((uint)map[srcArgb[i]] << 8);
            }
            else
            {
                int pxPerByte = 1 << wBits;
                int bitW = 8 >> wBits;
                for (int y = 0; y < height; y++)
                {
                    int srcRow = y * width;
                    int dstRow = y * packedW;
                    for (int px = 0; px < packedW; px++)
                    {
                        uint g = 0;
                        int baseX = px * pxPerByte;
                        for (int dx = 0; dx < pxPerByte; dx++)
                        {
                            int x = baseX + dx;
                            if (x >= width) break;
                            g |= (uint)(map[srcArgb[srcRow + x]] << (dx * bitW));
                        }
                        work[dstRow + px] = 0xFF000000u | (g << 8);
                    }
                }
            }
            curW = packedW;
        }
        else
        {
            if (useSubtractGreen)
            {
                work = (uint[])srcArgb.Clone();
                ApplyForwardSubtractGreen(work);
                bw.WriteBits(1, 1); // transform present
                bw.WriteBits(2, 2); // SubtractGreen
            }

            if (usePredictor)
            {
                if (ReferenceEquals(work, srcArgb)) work = (uint[])srcArgb.Clone();
                int sizeBits = Math.Max(width, height) >= 256 ? 5 : 4;
                uint[] modes = ApplyForwardPredictor(work, width, height, sizeBits, out int bwTiles, out int bhTiles);
                bw.WriteBits(1, 1); // transform present
                bw.WriteBits(0, 2); // Predictor
                bw.WriteBits(sizeBits - 2, 3);
                EncodeImageStream(ref bw, modes, bwTiles, bhTiles, isLevel0: false, ccBits: 0);
            }
        }

        bw.WriteBits(0, 1); // no more transforms
        EncodeImageStream(ref bw, work, curW, height, isLevel0: true, ccBits);
        return bw.ToArray();
    }

    private static void ApplyForwardSubtractGreen(uint[] pixels)
    {
        int i = 0;
        if (Avx2.IsSupported && pixels.Length >= 8)
        {
            ref uint pRef = ref MemoryMarshal.GetArrayDataReference(pixels);
            Vector256<byte> gMask = Vector256.Create(
                (byte)1, 0x80, 1, 0x80, 5, 0x80, 5, 0x80, 9, 0x80, 9, 0x80, 13, 0x80, 13, 0x80,
                1, 0x80, 1, 0x80, 5, 0x80, 5, 0x80, 9, 0x80, 9, 0x80, 13, 0x80, 13, 0x80);
            for (; i + 8 <= pixels.Length; i += 8)
            {
                Vector256<byte> v = Vector256.LoadUnsafe(ref pRef, (nuint)i).AsByte();
                Avx2.Subtract(v, Avx2.Shuffle(v, gMask)).AsUInt32().StoreUnsafe(ref pRef, (nuint)i);
            }
        }
        for (; i < pixels.Length; i++)
        {
            uint p = pixels[i];
            uint g = (p >> 8) & 0xFFu;
            uint r = ((p >> 16) - g) & 0xFFu;
            uint b = (p - g) & 0xFFu;
            pixels[i] = (p & 0xFF00FF00u) | (r << 16) | b;
        }
    }

    private static uint[] ApplyForwardPredictor(uint[] pixels, int width, int height, int sizeBits, out int bwTiles, out int bhTiles)
    {
        int blockSize = 1 << sizeBits;
        bwTiles = (width + blockSize - 1) >> sizeBits;
        bhTiles = (height + blockSize - 1) >> sizeBits;
        uint[] modes = new uint[bwTiles * bhTiles];
        uint[] orig = (uint[])pixels.Clone();

        for (int by = 0; by < bhTiles; by++)
        {
            int y0 = by * blockSize;
            int y1 = Math.Min(y0 + blockSize, height);
            for (int bx = 0; bx < bwTiles; bx++)
            {
                int x0 = bx * blockSize;
                int x1 = Math.Min(x0 + blockSize, width);

                int bestMode = 0;
                long bestCost = long.MaxValue;
                foreach (int mode in CandidatePredictors)
                {
                    long cost = 0;
                    for (int y = Math.Max(1, y0); y < y1; y++)
                    {
                        int row = y * width;
                        for (int x = Math.Max(1, x0); x < x1; x++)
                        {
                            uint pred = PredictPixel(orig, width, x, y, mode);
                            cost += ResidualCost(SubArgb(orig[row + x], pred));
                        }
                    }
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        bestMode = mode;
                    }
                }
                modes[(by * bwTiles) + bx] = 0xFF000000u | ((uint)bestMode << 8);

                for (int y = Math.Max(1, y0); y < y1; y++)
                {
                    int row = y * width;
                    for (int x = Math.Max(1, x0); x < x1; x++)
                    {
                        uint pred = PredictPixel(orig, width, x, y, bestMode);
                        pixels[row + x] = SubArgb(orig[row + x], pred);
                    }
                }
            }
        }

        // Row 0: (0,0) predicts 0xFF000000, x>0 predicts left
        pixels[0] = SubArgb(orig[0], 0xFF000000u);
        for (int x = 1; x < width; x++) pixels[x] = SubArgb(orig[x], orig[x - 1]);
        // Col 0 (y > 0): predicts top
        for (int y = 1; y < height; y++) pixels[y * width] = SubArgb(orig[y * width], orig[(y - 1) * width]);

        return modes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint PredictPixel(uint[] img, int width, int x, int y, int mode)
    {
        uint l = img[(y * width) + x - 1];
        uint t = img[((y - 1) * width) + x];
        uint tl = img[((y - 1) * width) + x - 1];
        uint tr = x + 1 < width ? img[((y - 1) * width) + x + 1] : img[y * width];
        return mode switch
        {
            0 => 0xFF000000u,
            1 => l,
            2 => t,
            3 => tr,
            4 => tl,
            7 => Average2(l, t),
            11 => WebPDecoder.SelectPredictorScalar(l, t, tl),
            12 => ClampAddSubtractFull(l, t, tl),
            _ => l
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Average2(uint a, uint b) => (((a ^ b) & 0xFEFEFEFEu) >> 1) + (a & b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ClampAddSubtractFull(uint l, uint t, uint tl)
    {
        int b = Math.Clamp((int)(l & 0xFFu) + (int)(t & 0xFFu) - (int)(tl & 0xFFu), 0, 255);
        int g = Math.Clamp((int)((l >> 8) & 0xFFu) + (int)((t >> 8) & 0xFFu) - (int)((tl >> 8) & 0xFFu), 0, 255);
        int r = Math.Clamp((int)((l >> 16) & 0xFFu) + (int)((t >> 16) & 0xFFu) - (int)((tl >> 16) & 0xFFu), 0, 255);
        int a = Math.Clamp((int)(l >> 24) + (int)(t >> 24) - (int)(tl >> 24), 0, 255);
        return ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ResidualCost(uint d)
    {
        int a = (int)(d >> 24); if (a > 128) a = 256 - a;
        int r = (int)((d >> 16) & 0xFFu); if (r > 128) r = 256 - r;
        int g = (int)((d >> 8) & 0xFFu); if (g > 128) g = 256 - g;
        int b = (int)(d & 0xFFu); if (b > 128) b = 256 - b;
        return a + r + g + b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SubArgb(uint a, uint b)
    {
        uint lo = ((a & 0x00FF00FFu) + 0x01000100u - (b & 0x00FF00FFu)) & 0x00FF00FFu;
        uint hi = (((a >> 8) & 0x00FF00FFu) + 0x01000100u - ((b >> 8) & 0x00FF00FFu)) & 0x00FF00FFu;
        return lo | (hi << 8);
    }

    private readonly struct Token
    {
        // Kind: 0 = literal ARGB, 1 = LZ77 (Len, Dist), 2 = ColorCache index
        public readonly byte Kind;
        public readonly uint Value;
        public readonly int Dist;

        private Token(byte kind, uint value, int dist) { Kind = kind; Value = value; Dist = dist; }
        public static Token Literal(uint argb) => new(0, argb, 0);
        public static Token Copy(int len, int dist) => new(1, (uint)len, dist);
        public static Token Cache(int idx) => new(2, (uint)idx, 0);
    }

    private static void EncodeImageStream(ref LsbBitWriter bw, uint[] pixels, int width, int height, bool isLevel0, int ccBits)
    {
        int count = width * height;
        int ccSize = ccBits > 0 ? (1 << ccBits) : 0;
        int ccShift = 32 - ccBits;
        uint[]? cc = ccSize > 0 ? new uint[ccSize] : null;
        bool[]? ccValid = ccSize > 0 ? new bool[ccSize] : null;

        int[] head = new int[HashSize];
        int[] prev = new int[count];
        Array.Fill(head, -1);

        var tokens = new List<Token>(count);
        int pos = 0;
        while (pos < count)
        {
            int bestLen = 0;
            int bestDist = 0;

            if (pos + MinMatch <= count)
            {
                uint h = HashPair(pixels[pos], pixels[pos + 1]);
                int cand = head[h];
                int maxLen = Math.Min(MaxMatch, count - pos);
                int steps = 0;
                while (cand >= 0 && steps++ < MaxChain)
                {
                    int dist = pos - cand;
                    if (dist > 1_048_456) break;
                    int len = 0;
                    while (len < maxLen && pixels[cand + len] == pixels[pos + len]) len++;
                    if (len > bestLen)
                    {
                        bestLen = len;
                        bestDist = dist;
                        if (len == maxLen) break;
                    }
                    cand = prev[cand];
                }
            }

            if (bestLen >= MinMatch)
            {
                tokens.Add(Token.Copy(bestLen, bestDist));
                for (int k = 0; k < bestLen; k++)
                {
                    int idx = pos + k;
                    if (cc is not null)
                    {
                        uint p = pixels[idx];
                        int cIdx = (int)((0x1e35a7bdu * p) >> ccShift);
                        cc[cIdx] = p;
                        ccValid![cIdx] = true;
                    }
                    if (idx + 1 < count)
                    {
                        uint h = HashPair(pixels[idx], pixels[idx + 1]);
                        prev[idx] = head[h];
                        head[h] = idx;
                    }
                }
                pos += bestLen;
            }
            else
            {
                uint p = pixels[pos];
                bool hit = false;
                if (cc is not null)
                {
                    int cIdx = (int)((0x1e35a7bdu * p) >> ccShift);
                    if (ccValid![cIdx] && cc[cIdx] == p)
                    {
                        tokens.Add(Token.Cache(cIdx));
                        hit = true;
                    }
                    else
                    {
                        cc[cIdx] = p;
                        ccValid[cIdx] = true;
                    }
                }
                if (!hit) tokens.Add(Token.Literal(p));

                if (pos + 1 < count)
                {
                    uint h = HashPair(pixels[pos], pixels[pos + 1]);
                    prev[pos] = head[h];
                    head[h] = pos;
                }
                pos++;
            }
        }

        // Write color cache header & meta-huffman flag
        if (ccBits > 0)
        {
            bw.WriteBits(1, 1);
            bw.WriteBits(ccBits, 4);
        }
        else
        {
            bw.WriteBits(0, 1);
        }
        if (isLevel0) bw.WriteBits(0, 1); // no meta-huffman

        int greenAlpha = 256 + 24 + ccSize;
        long[] gFreq = new long[greenAlpha];
        long[] rFreq = new long[256];
        long[] bFreq = new long[256];
        long[] aFreq = new long[256];
        long[] dFreq = new long[40];

        foreach (Token t in tokens)
        {
            if (t.Kind == 0)
            {
                gFreq[(t.Value >> 8) & 0xFF]++;
                rFreq[(t.Value >> 16) & 0xFF]++;
                bFreq[t.Value & 0xFF]++;
                aFreq[t.Value >> 24]++;
            }
            else if (t.Kind == 1)
            {
                PrefixEncode((int)t.Value, out int lenCode, out _, out _);
                gFreq[256 + lenCode]++;
                int planeCode = DistanceToPlaneCode(width, t.Dist);
                PrefixEncode(planeCode, out int distCode, out _, out _);
                dFreq[distCode]++;
            }
            else
            {
                gFreq[280 + t.Value]++;
            }
        }

        HuffCode gCode = WriteHuffmanTree(ref bw, gFreq, greenAlpha);
        HuffCode rCode = WriteHuffmanTree(ref bw, rFreq, 256);
        HuffCode bCode = WriteHuffmanTree(ref bw, bFreq, 256);
        HuffCode aCode = WriteHuffmanTree(ref bw, aFreq, 256);
        HuffCode dCode = WriteHuffmanTree(ref bw, dFreq, 40);

        foreach (Token t in tokens)
        {
            if (t.Kind == 0)
            {
                EmitSym(ref bw, gCode, (int)((t.Value >> 8) & 0xFF));
                EmitSym(ref bw, rCode, (int)((t.Value >> 16) & 0xFF));
                EmitSym(ref bw, bCode, (int)(t.Value & 0xFF));
                EmitSym(ref bw, aCode, (int)(t.Value >> 24));
            }
            else if (t.Kind == 1)
            {
                PrefixEncode((int)t.Value, out int lenCode, out int lenExtraBits, out int lenExtra);
                EmitSym(ref bw, gCode, 256 + lenCode);
                if (lenExtraBits > 0) bw.WriteBits(lenExtra, lenExtraBits);

                int planeCode = DistanceToPlaneCode(width, t.Dist);
                PrefixEncode(planeCode, out int distCode, out int distExtraBits, out int distExtra);
                EmitSym(ref bw, dCode, distCode);
                if (distExtraBits > 0) bw.WriteBits(distExtra, distExtraBits);
            }
            else
            {
                EmitSym(ref bw, gCode, 280 + (int)t.Value);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HashPair(uint a, uint b)
    {
        uint h = (a * 0x9E3779B1u) ^ (b * 0x85EBCA77u);
        return h >> (32 - HashBits);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PrefixEncode(int val, out int code, out int extraBits, out int extra)
    {
        if (val <= 4)
        {
            code = val - 1;
            extraBits = 0;
            extra = 0;
            return;
        }
        int v = val - 1;
        int msb = BitOperations.Log2((uint)v);
        extraBits = msb - 1;
        int bit = (v >> extraBits) & 1;
        code = (2 * msb) + bit;
        int offset = (2 + bit) << extraBits;
        extra = v - offset;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DistanceToPlaneCode(int width, int distance)
    {
        int yi = distance / width;
        int xi = distance % width;
        if (xi > width / 2)
        {
            xi -= width;
            yi++;
        }
        if (yi <= 7 && xi is >= -7 and <= 8)
        {
            byte code = ReverseDistLut[(yi * 17) + (xi + 8)];
            if (code != 0) return code;
        }
        return distance + 120;
    }

    private readonly struct HuffCode(int[] revCodes, int[] lengths)
    {
        public readonly int[] RevCodes = revCodes;
        public readonly int[] Lengths = lengths;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitSym(ref LsbBitWriter bw, HuffCode h, int sym)
    {
        int len = h.Lengths[sym];
        if (len > 0) bw.WriteBits(h.RevCodes[sym], len);
    }

    private static HuffCode WriteHuffmanTree(ref LsbBitWriter bw, long[] freq, int alphabetSize)
    {
        int used = 0, s0 = 0, s1 = 0;
        for (int i = 0; i < alphabetSize; i++)
        {
            if (freq[i] > 0)
            {
                if (used == 0) s0 = i;
                else if (used == 1) s1 = i;
                used++;
            }
        }

        int[] lengths = new int[alphabetSize];
        int[] revCodes = new int[alphabetSize];

        if (used <= 1)
        {
            bw.WriteBits(1, 1); // simple
            bw.WriteBits(0, 1); // 1 symbol
            int first8 = s0 > 1 ? 1 : 0;
            bw.WriteBits(first8, 1);
            bw.WriteBits(s0, first8 == 1 ? 8 : 1);
            return new HuffCode(revCodes, lengths);
        }

        if (used == 2 && s0 < 256 && s1 < 256)
        {
            bw.WriteBits(1, 1); // simple
            bw.WriteBits(1, 1); // 2 symbols
            int first8 = s0 > 1 ? 1 : 0;
            bw.WriteBits(first8, 1);
            bw.WriteBits(s0, first8 == 1 ? 8 : 1);
            bw.WriteBits(s1, 8);
            lengths[s0] = 1; revCodes[s0] = 0;
            lengths[s1] = 1; revCodes[s1] = 1;
            return new HuffCode(revCodes, lengths);
        }

        BuildLimitedLengths(freq, alphabetSize, 15, lengths);
        AssignCanonicalReversedCodes(lengths, alphabetSize, 15, revCodes);

        // Encode lengths using RLE 16 / 17 / 18
        var clSyms = new List<(int Sym, int Extra, int ExtraBits)>(alphabetSize);
        long[] clFreq = new long[19];
        int prevNonZero = 8;
        int idx = 0;
        while (idx < alphabetSize)
        {
            int cur = lengths[idx];
            int run = 1;
            while (idx + run < alphabetSize && lengths[idx + run] == cur) run++;

            if (cur == 0)
            {
                int rem = run;
                while (rem >= 11)
                {
                    int take = Math.Min(rem, 138);
                    clSyms.Add((18, take - 11, 7));
                    clFreq[18]++;
                    rem -= take;
                }
                if (rem >= 3)
                {
                    clSyms.Add((17, rem - 3, 3));
                    clFreq[17]++;
                    rem = 0;
                }
                while (rem-- > 0)
                {
                    clSyms.Add((0, 0, 0));
                    clFreq[0]++;
                }
            }
            else
            {
                clSyms.Add((cur, 0, 0));
                clFreq[cur]++;
                int rem = run - 1;
                prevNonZero = cur;
                while (rem >= 3)
                {
                    int take = Math.Min(rem, 6);
                    clSyms.Add((16, take - 3, 2));
                    clFreq[16]++;
                    rem -= take;
                }
                while (rem-- > 0)
                {
                    clSyms.Add((cur, 0, 0));
                    clFreq[cur]++;
                }
            }
            _ = prevNonZero;
            idx += run;
        }

        int[] clLens = new int[19];
        int[] clRev = new int[19];
        int clUsed = 0;
        for (int i = 0; i < 19; i++) if (clFreq[i] > 0) clUsed++;
        if (clUsed > 1)
        {
            BuildLimitedLengths(clFreq, 19, 7, clLens);
            AssignCanonicalReversedCodes(clLens, 19, 7, clRev);
        }
        else
        {
            for (int i = 0; i < 19; i++) if (clFreq[i] > 0) { clLens[i] = 1; break; }
        }

        int numCl = 19;
        while (numCl > 4 && clLens[CodeLengthCodeOrder[numCl - 1]] == 0) numCl--;

        bw.WriteBits(0, 1); // normal
        bw.WriteBits(numCl - 4, 4);
        for (int i = 0; i < numCl; i++)
            bw.WriteBits(clLens[CodeLengthCodeOrder[i]], 3);
        bw.WriteBits(0, 1); // use_max_symbol = 0

        foreach ((int sym, int extra, int extraBits) in clSyms)
        {
            if (clUsed > 1) bw.WriteBits(clRev[sym], clLens[sym]);
            if (extraBits > 0) bw.WriteBits(extra, extraBits);
        }

        return new HuffCode(revCodes, lengths);
    }

    private static void BuildLimitedLengths(long[] freq, int alphabetSize, int maxBits, int[] outLengths)
    {
        Array.Clear(outLengths, 0, alphabetSize);
        var active = new List<(long Freq, int FirstSym)>(alphabetSize);
        int[] codeSize = new int[alphabetSize];
        int[] others = new int[alphabetSize];
        long[] f = new long[alphabetSize];
        Array.Fill(others, -1);

        int count = 0;
        for (int i = 0; i < alphabetSize; i++)
        {
            if (freq[i] > 0) { f[i] = freq[i]; count++; }
        }
        if (count == 0) return;
        if (count == 1)
        {
            for (int i = 0; i < alphabetSize; i++) if (freq[i] > 0) { outLengths[i] = 1; return; }
        }

        // Standard iterative Huffman merge (no pseudo-symbol needed for complete VP8L tree)
        while (true)
        {
            int c1 = -1, c2 = -1;
            long v1 = long.MaxValue, v2 = long.MaxValue;
            for (int i = 0; i < alphabetSize; i++)
            {
                if (f[i] != 0 && f[i] < v1)
                {
                    v2 = v1; c2 = c1;
                    v1 = f[i]; c1 = i;
                }
                else if (f[i] != 0 && f[i] < v2)
                {
                    v2 = f[i]; c2 = i;
                }
            }
            if (c2 < 0) break;
            f[c1] += f[c2];
            f[c2] = 0;

            codeSize[c1]++;
            while (others[c1] >= 0) { c1 = others[c1]; codeSize[c1]++; }
            others[c1] = c2;
            codeSize[c2]++;
            while (others[c2] >= 0) { c2 = others[c2]; codeSize[c2]++; }
        }

        int[] bits = new int[65];
        int maxObserved = 0;
        for (int i = 0; i < alphabetSize; i++)
        {
            if (codeSize[i] > 0)
            {
                int l = Math.Min(codeSize[i], 64);
                bits[l]++;
                if (l > maxObserved) maxObserved = l;
            }
        }

        for (int i = maxObserved; i > maxBits; i--)
        {
            while (bits[i] > 0)
            {
                int j = i - 2;
                while (j >= 1 && bits[j] == 0) j--;
                if (j < 1) break;
                bits[i] -= 2;
                bits[i - 1] += 1;
                bits[j + 1] += 2;
                bits[j] -= 1;
            }
        }

        var syms = new int[count];
        int p = 0;
        for (int i = 0; i < alphabetSize; i++)
            if (freq[i] > 0) syms[p++] = i;
        Array.Sort(syms, (a, b) =>
        {
            int cmp = freq[b].CompareTo(freq[a]);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });

        int sp = 0;
        for (int len = 1; len <= maxBits; len++)
        {
            int n = bits[len];
            for (int k = 0; k < n && sp < syms.Length; k++)
                outLengths[syms[sp++]] = len;
        }
        _ = active;
    }

    private static void AssignCanonicalReversedCodes(int[] lengths, int alphabetSize, int maxBits, int[] outRevCodes)
    {
        Span<int> blCount = stackalloc int[maxBits + 1];
        for (int i = 0; i < alphabetSize; i++)
        {
            int l = lengths[i];
            if (l > 0) blCount[l]++;
        }

        Span<int> nextCode = stackalloc int[maxBits + 1];
        int code = 0;
        for (int bits = 1; bits <= maxBits; bits++)
        {
            code = (code + blCount[bits - 1]) << 1;
            nextCode[bits] = code;
        }

        for (int s = 0; s < alphabetSize; s++)
        {
            int len = lengths[s];
            if (len <= 0) continue;
            int c = nextCode[len]++;
            outRevCodes[s] = ReverseBits(c, len);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReverseBits(int val, int bits)
    {
        int r = 0;
        for (int i = 0; i < bits; i++)
        {
            r = (r << 1) | (val & 1);
            val >>= 1;
        }
        return r;
    }

    private ref struct LsbBitWriter(int initialCapacity)
    {
        private readonly List<byte> _bytes = new(initialCapacity);
        private ulong _cur = 0;
        private int _bits = 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteBits(int value, int count)
        {
            if (count <= 0) return;
            _cur |= (ulong)((uint)value & ((1u << count) - 1u)) << _bits;
            _bits += count;
            while (_bits >= 8)
            {
                _bytes.Add((byte)(_cur & 0xFF));
                _cur >>= 8;
                _bits -= 8;
            }
        }

        public byte[] ToArray()
        {
            if (_bits > 0)
            {
                _bytes.Add((byte)(_cur & 0xFF));
                _bits = 0;
            }
            return [.. _bytes];
        }
    }
}
