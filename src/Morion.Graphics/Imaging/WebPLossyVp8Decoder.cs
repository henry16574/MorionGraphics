using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Imaging;

/// <summary>
/// 純託管 RFC 6386 Lossy WebP (<c>VP8 </c>) Keyframe 解碼器：
/// 支援暫存器駐留布林算術解碼、巨集區塊模式、16×16 / 4×4 / 色度幀內預測、SSE4.1 IDCT、AVX2 迴圈濾波與 AVX2 YCbCr->RGBA 轉換。
/// </summary>
internal static partial class WebPLossyVp8Decoder
{
    private static ReadOnlySpan<sbyte> SegTree => [2, 4, 0, -1, -2, -3];
    private static ReadOnlySpan<sbyte> YModeTree => [-4, 2, 4, 6, 0, -1, -2, -3];
    private static ReadOnlySpan<byte> YModeProbs => [145, 156, 163, 128];
    private static ReadOnlySpan<sbyte> BModeTree => [0, 2, -1, 4, -2, 6, 8, 12, -3, 10, -5, -6, -4, 14, -7, 16, -8, -9];
    private static ReadOnlySpan<sbyte> UvModeTree => [0, 2, -1, 4, -2, -3];
    private static ReadOnlySpan<byte> UvModeProbs => [142, 114, 183];
        [InlineArray(4)]
        private struct InlineSByte4 { private sbyte _e0; }

        [InlineArray(4)]
        private struct InlineByte4 { private byte _e0; }

        [InlineArray(4)]
        private struct InlineQuant4 { private (int YDc, int YAc, int Y2Dc, int Y2Ac, int UvDc, int UvAc) _e0; }

    private static readonly byte[] DcQ =
    [
        4, 5, 6, 7, 8, 9, 10, 10, 11, 12, 13, 14, 15, 16, 17, 17, 18, 19, 20, 20, 21, 21, 22, 22, 23, 23, 24, 25, 25, 26, 27, 28,
        29, 30, 31, 32, 33, 34, 35, 36, 37, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58,
        59, 60, 61, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 76, 77, 78, 79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89,
        91, 93, 95, 96, 98, 100, 101, 102, 104, 106, 108, 110, 112, 114, 116, 118, 122, 124, 126, 128, 130, 132, 134, 136, 138, 140, 143, 145, 148, 151, 154, 157
    ];

    private static readonly ushort[] AcQ =
    [
        4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35,
        36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 60, 62, 64, 66, 68, 70, 72, 74, 76,
        78, 80, 82, 84, 86, 88, 90, 92, 94, 96, 98, 100, 102, 104, 106, 108, 110, 112, 114, 116, 119, 122, 125, 128, 131, 134, 137, 140, 143, 146, 149, 152,
        155, 158, 161, 164, 167, 170, 173, 177, 181, 185, 189, 193, 197, 201, 205, 209, 213, 217, 221, 225, 229, 234, 239, 245, 249, 254, 259, 264, 269, 274, 279, 284
    ];

    private static readonly byte[] DefaultCoeffProbs = WebPVp8Tables.DefaultCoeffProbs;
    private static readonly byte[] CoeffUpdateProbs = WebPVp8Tables.CoeffUpdateProbs;

    public static bool TryDecode(ReadOnlySpan<byte> vp8, [NotNullWhen(true)] out RgbaImage? image) =>
        TryDecodeCore(vp8, allowPipeline: MorionExecutionOptions.EnableIntraImageMultiThreading, reusableRgba: null, out image, out _, out _, out _);

    /// <param name="vp8">VP8 位元流（不含 RIFF 容器）。</param>
    /// <param name="allowPipeline">為 true 時，大型影像將迴圈濾波與 RGBA 轉換交由背景執行緒與熵解碼重疊執行；為 false 則完全單緒（供驗證輸出一致性）。</param>
    /// <param name="image">解碼成功時回傳的 RGBA 影像。</param>
    internal static bool TryDecode(ReadOnlySpan<byte> vp8, bool allowPipeline, [NotNullWhen(true)] out RgbaImage? image) =>
        TryDecodeCore(vp8, allowPipeline, reusableRgba: null, out image, out _, out _, out _);

    internal static bool TryDecodeInto(ReadOnlySpan<byte> vp8, byte[] dstRgba, out int width, out int height, out string? error)
    {
        if (TryDecodeCore(vp8, allowPipeline: MorionExecutionOptions.EnableIntraImageMultiThreading, dstRgba, out _, out width, out height, out string? innerErr))
        {
            error = null;
            return true;
        }
        error = innerErr;
        return false;
    }

    private static bool TryDecodeCore(
        ReadOnlySpan<byte> vp8, bool allowPipeline, byte[]? reusableRgba,
        out RgbaImage? image, out int width, out int height, out string? error)
    {
        image = null;
        width = 0;
        height = 0;
        error = null;
        if (vp8.Length < 10) return false;

        uint frameTag = (uint)(vp8[0] | (vp8[1] << 8) | (vp8[2] << 16));
        bool isKeyFrame = (frameTag & 1) == 0;
        uint part0Len = frameTag >> 5;
        if (!isKeyFrame || vp8[3] != 0x9D || vp8[4] != 0x01 || vp8[5] != 0x2A) return false;

        width = BinaryPrimitives.ReadUInt16LittleEndian(vp8.Slice(6, 2)) & 0x3FFF;
        height = BinaryPrimitives.ReadUInt16LittleEndian(vp8.Slice(8, 2)) & 0x3FFF;
        if (width <= 0 || height <= 0 || (long)width * height > RgbaImage.MaxPixelCount) return false;
        if (reusableRgba is not null && reusableRgba.Length < width * height * 4)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {width * height * 4} bytes, got {reusableRgba.Length}.";
            return false;
        }

        int part0Start = 10;
        int part0End = part0Start + (int)part0Len;
        if (part0Len == 0 || part0End >= vp8.Length) return false;

        var hdrReader = new BoolDecoder(vp8[part0Start..part0End]);
        if (!ParseFrameHeader(ref hdrReader, vp8[part0End..], out var hdr, out byte[]? rentedCoeffProbs, out (int Offset, int Length)[]? multiParts, out (int Offset, int Length) firstPart))
        {
            if (rentedCoeffProbs is not null) ArrayPool<byte>.Shared.Return(rentedCoeffProbs);
            return false;
        }

        int mbW = (width + 15) >> 4;
        int mbH = (height + 15) >> 4;
        int yStride = mbW * 16;
        int cStride = mbW * 8;
        int yLen = yStride * mbH * 16;
        int cLen = cStride * mbH * 8;
        int totalPlaneBytes = yLen + (2 * cLen);
        int allocPlaneBytes = totalPlaneBytes + 16;
        bool pipelined = allowPipeline && !Thread.CurrentThread.IsThreadPoolThread && totalPlaneBytes > 8192 && mbW * mbH >= 1024 && Environment.ProcessorCount > 1;
        bool deferYuvForSmallFrame = !pipelined && totalPlaneBytes <= 8192;

        byte[]? rentedPlanes = allocPlaneBytes > 8208 ? ArrayPool<byte>.Shared.Rent(allocPlaneBytes) : null;
        Span<byte> planeBuf = rentedPlanes is not null ? rentedPlanes.AsSpan(0, allocPlaneBytes) : stackalloc byte[allocPlaneBytes];
        Span<byte> yPlane = planeBuf.Slice(0, yLen);
        Span<byte> uPlane = planeBuf.Slice(yLen, cLen);
        Span<byte> vPlane = planeBuf.Slice(yLen + cLen, cLen);
        planeBuf.Slice(totalPlaneBytes, 16).Clear();

        int topBytes = mbW * 13;
        byte[]? rentedTop = mbW > 128 ? ArrayPool<byte>.Shared.Rent(topBytes) : null;
        Span<byte> topBuf = rentedTop is not null ? rentedTop.AsSpan(0, topBytes) : stackalloc byte[topBytes];
        topBuf.Clear();
        Span<byte> topYNonZero = topBuf.Slice(0, mbW * 4);
        Span<byte> topUNonZero = topBuf.Slice(mbW * 4, mbW * 2);
        Span<byte> topVNonZero = topBuf.Slice(mbW * 6, mbW * 2);
        Span<byte> topY2NonZero = topBuf.Slice(mbW * 8, mbW);
        Span<byte> topBModes = topBuf.Slice(mbW * 9, mbW * 4);

        // 管線化迴圈濾波僅需 2 列緩衝（目前列與前一列），消除大型影像的 ArrayPool 租用
        int infoBufLen = pipelined ? mbW * mbH : mbW * 2;
        WebPLossyVp8MacroblockFilterInfo[]? rentedFilterInfos = infoBufLen > 512
            ? ArrayPool<WebPLossyVp8MacroblockFilterInfo>.Shared.Rent(infoBufLen)
            : null;
        Span<WebPLossyVp8MacroblockFilterInfo> mbFilterInfos = rentedFilterInfos is not null
            ? rentedFilterInfos.AsSpan(0, infoBufLen)
            : stackalloc WebPLossyVp8MacroblockFilterInfo[infoBufLen];

        PostProcessPipeline? pipeline = null;
        try
        {
            Span<byte> leftYNonZero = stackalloc byte[4];
            Span<byte> leftUNonZero = stackalloc byte[2];
            Span<byte> leftVNonZero = stackalloc byte[2];
            Span<byte> leftBModes = stackalloc byte[4];
            Span<byte> bModes = stackalloc byte[16];
            Span<short> y2Pred = stackalloc short[16];
            Span<short> blk = stackalloc short[16];

            bool singlePartition = multiParts is null;
            var partStates = singlePartition ? null : new (int Pos, ulong Value, uint Rm1, int BitCount)[multiParts!.Length];
            ReadOnlySpan<byte> restSpan = vp8[part0End..];
            var singleTok = singlePartition
                ? new BoolDecoder(restSpan.Slice(firstPart.Offset, firstPart.Length))
                : default;
            if (!singlePartition)
            {
                for (int i = 0; i < multiParts!.Length; i++)
                {
                    ReadOnlySpan<byte> pSpan = restSpan.Slice(multiParts[i].Offset, multiParts[i].Length);
                    var dec = new BoolDecoder(pSpan);
                    partStates![i] = dec.SaveState();
                }
            }

            blk.Clear();
            y2Pred.Clear();
            bool y2NeedsClear = false;
            InlineQuant4 segQuants = default;
            if (hdr.SegEnabled)
            {
                for (int sq = 0; sq < 4; sq++) segQuants[sq] = hdr.GetQuantizers(sq);
            }
            (int yDcQConst, int yAcQConst, int y2DcQConst, int y2AcQConst, int uvDcQConst, int uvAcQConst) = hdr.SegEnabled ? segQuants[0] : hdr.GetQuantizers(0);

            ref byte coeffProbsRef = ref MemoryMarshal.GetArrayDataReference(hdr.CoeffProbs);
            ref byte y2ProbsRef = ref Unsafe.Add(ref coeffProbsRef, 264);
            ref byte uvProbsRef = ref Unsafe.Add(ref coeffProbsRef, 528);
            ref byte bPredYProbsRef = ref Unsafe.Add(ref coeffProbsRef, 792);
            ref byte yPlaneRef = ref MemoryMarshal.GetReference(yPlane);
            ref byte uPlaneRef = ref MemoryMarshal.GetReference(uPlane);
            ref byte vPlaneRef = ref MemoryMarshal.GetReference(vPlane);
            ref byte topYRef = ref MemoryMarshal.GetReference(topYNonZero);
            ref byte topURef = ref MemoryMarshal.GetReference(topUNonZero);
            ref byte topVRef = ref MemoryMarshal.GetReference(topVNonZero);
            ref byte topY2Ref = ref MemoryMarshal.GetReference(topY2NonZero);
            ref byte leftYRef = ref MemoryMarshal.GetReference(leftYNonZero);
            ref byte leftURef = ref MemoryMarshal.GetReference(leftUNonZero);
            ref byte leftVRef = ref MemoryMarshal.GetReference(leftVNonZero);
            ref byte bModesRef = ref MemoryMarshal.GetReference(bModes);
            ref short y2PredRef = ref MemoryMarshal.GetReference(y2Pred);
            ref short blkRef = ref MemoryMarshal.GetReference(blk);
            ref byte keyBModeProbsRef = ref MemoryMarshal.GetArrayDataReference(WebPVp8Tables.KeyFrameBModeProbs);
            ref sbyte bModeTreeRef = ref MemoryMarshal.GetReference(BModeTree);
            ref sbyte yModeTreeRef = ref MemoryMarshal.GetReference(YModeTree);
            ref byte yModeProbsRef = ref MemoryMarshal.GetReference(YModeProbs);
            ref sbyte uvModeTreeRef = ref MemoryMarshal.GetReference(UvModeTree);
            ref byte uvModeProbsRef = ref MemoryMarshal.GetReference(UvModeProbs);
            ref sbyte segTreeRef = ref MemoryMarshal.GetReference(SegTree);
            ref byte segProbsRef = ref hdr.SegProbs[0];

            WebPLossyVp8LoopFilter.PreparedLoopFilter lfPrepared = WebPLossyVp8LoopFilter.Prepare(hdr.ToLoopFilterParams());
            byte[] rgba = reusableRgba ?? GC.AllocateUninitializedArray<byte>(width * height * 4);
            int nextRgbaRow = 0;
            if (pipelined)
            {
                pipeline = new PostProcessPipeline(
                    rentedPlanes!, yLen, cLen, yStride, cStride, width, height, mbW, mbH, rgba,
                    rentedFilterInfos!, in lfPrepared);
                pipeline.Start();
            }

            ulong hdrVal = hdrReader._value;
            uint hdrRm1 = hdrReader._rm1;
            int hdrBits = hdrReader._bitCount;
            bool segUpdate = hdr.SegEnabled && hdr.SegUpdateMap;
            bool hasSkip = hdr.HasSkipProb;
            byte skipProb = hdr.SkipProb;

            for (int mby = 0; mby < mbH; mby++)
            {
                leftYNonZero.Clear();
                leftUNonZero.Clear();
                leftVNonZero.Clear();
                byte leftY2NonZero = 0;
                leftBModes.Clear();

                int pIdx = singlePartition ? 0 : mby % multiParts!.Length;
                BoolDecoder tok = singlePartition
                    ? singleTok
                    : new BoolDecoder(restSpan.Slice(multiParts![pIdx].Offset, multiParts[pIdx].Length), partStates![pIdx]);

                Span<WebPLossyVp8MacroblockFilterInfo> curRowInfos = mbFilterInfos.Slice((pipelined ? mby : (mby & 1)) * mbW, mbW);
                ref WebPLossyVp8MacroblockFilterInfo curRowInfoRef = ref MemoryMarshal.GetReference(curRowInfos);
                int yBaseY = mby * 16;
                int cBaseY = mby * 8;
                ulong tVal = tok._value;
                uint tRm1 = tok._rm1;
                int tBits = tok._bitCount;

                for (int mbx = 0; mbx < mbW; mbx++)
                {
                    int segId = segUpdate ? ReadTreeLocal(ref hdrReader, ref hdrVal, ref hdrRm1, ref hdrBits, ref segTreeRef, ref segProbsRef) : 0;
                    bool skipCoeff = hasSkip && ReadBitLocal56(ref hdrReader, ref hdrVal, ref hdrRm1, ref hdrBits, skipProb) == 1;
                    int yMode = ReadTreeLocal(ref hdrReader, ref hdrVal, ref hdrRm1, ref hdrBits, ref yModeTreeRef, ref yModeProbsRef);

                    int mbx4 = mbx * 4;
                    if (yMode == 4) // B_PRED
                    {
                        for (int by = 0; by < 4; by++)
                        {
                            int by4 = by * 4;
                            for (int bx = 0; bx < 4; bx++)
                            {
                                int topMode = by == 0 ? topBModes[mbx4 + bx] : bModes[by4 - 4 + bx];
                                int leftMode = bx == 0 ? leftBModes[by] : bModes[by4 + bx - 1];
                                ref byte ctxProbRef = ref Unsafe.Add(ref keyBModeProbsRef, ((topMode * 10) + leftMode) * 9);
                                bModes[by4 + bx] = (byte)ReadTreeLocal(ref hdrReader, ref hdrVal, ref hdrRm1, ref hdrBits, ref bModeTreeRef, ref ctxProbRef);
                            }
                        }
                        for (int k = 0; k < 4; k++)
                        {
                            topBModes[mbx4 + k] = bModes[12 + k];
                            leftBModes[k] = bModes[(k * 4) + 3];
                        }
                    }
                    else
                    {
                        byte mapped = (byte)(yMode switch { 0 => 0, 1 => 2, 2 => 3, 3 => 1, _ => 0 });
                        topBModes[mbx4] = mapped; topBModes[mbx4 + 1] = mapped; topBModes[mbx4 + 2] = mapped; topBModes[mbx4 + 3] = mapped;
                        leftBModes[0] = mapped; leftBModes[1] = mapped; leftBModes[2] = mapped; leftBModes[3] = mapped;
                    }

                    int uvMode = ReadTreeLocal(ref hdrReader, ref hdrVal, ref hdrRm1, ref hdrBits, ref uvModeTreeRef, ref uvModeProbsRef);
                    (int yDcQ, int yAcQ, int y2DcQ, int y2AcQ, int uvDcQ, int uvAcQ) = segId == 0
                        ? (yDcQConst, yAcQConst, y2DcQConst, y2AcQConst, uvDcQConst, uvAcQConst)
                        : segQuants[segId & 3];

                    int yBaseX = mbx * 16;
                    int cBaseX = mbx * 8;
                    bool mbNonZero = false;

                    if (skipCoeff)
                    {
                        if (yMode != 4)
                        {
                            leftY2NonZero = 0;
                            Unsafe.Add(ref topY2Ref, mbx) = 0;
                            Predict16x16(ref yPlaneRef, yStride, yBaseX, yBaseY, yMode);
                        }
                        else
                        {
                            for (int by = 0; by < 4; by++)
                            {
                                int by4 = by * 4;
                                int py = yBaseY + by4;
                                for (int bx = 0; bx < 4; bx++)
                                    Predict4x4(ref yPlaneRef, yStride, yBaseX + (bx * 4), py, Unsafe.Add(ref bModesRef, by4 + bx));
                            }
                        }
                        Unsafe.WriteUnaligned(ref leftYRef, 0u);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref topYRef, mbx4), 0u);
                        Predict8x8(ref uPlaneRef, cStride, cBaseX, cBaseY, uvMode);
                        Predict8x8(ref vPlaneRef, cStride, cBaseX, cBaseY, uvMode);
                        Unsafe.WriteUnaligned(ref leftURef, (ushort)0);
                        Unsafe.WriteUnaligned(ref leftVRef, (ushort)0);
                        int mbx2 = mbx * 2;
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref topURef, mbx2), (ushort)0);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref topVRef, mbx2), (ushort)0);
                    }
                    else if (yMode == 4) // B_PRED (non-skip)
                    {
                        int yMetaBase = (yDcQ << 3) | (yAcQ << 13);
                        mbNonZero |= DecodeLumaBPred(
                            ref tok, ref tVal, ref tRm1, ref tBits, ref bPredYProbsRef, yMetaBase,
                            ref yPlaneRef, yStride, yBaseX, yBaseY,
                            ref bModesRef, ref leftYRef, ref Unsafe.Add(ref topYRef, mbx4), ref blkRef);

                        int uvMetaBase = (uvDcQ << 3) | (uvAcQ << 13);
                        Predict8x8(ref uPlaneRef, cStride, cBaseX, cBaseY, uvMode);
                        Predict8x8(ref vPlaneRef, cStride, cBaseX, cBaseY, uvMode);
                        int mbx2 = mbx * 2;
                        mbNonZero |= DecodeChromaPlane(ref tok, ref tVal, ref tRm1, ref tBits, ref uvProbsRef, uvMetaBase, ref uPlaneRef, cStride, cBaseX, cBaseY, ref leftURef, ref Unsafe.Add(ref topURef, mbx2), ref blkRef);
                        mbNonZero |= DecodeChromaPlane(ref tok, ref tVal, ref tRm1, ref tBits, ref uvProbsRef, uvMetaBase, ref vPlaneRef, cStride, cBaseX, cBaseY, ref leftVRef, ref Unsafe.Add(ref topVRef, mbx2), ref blkRef);
                    }
                    else // 16x16 Luma mode (non-skip)
                    {
                        if (y2NeedsClear) { y2Pred.Clear(); y2NeedsClear = false; }
                        int y2Meta = (y2DcQ << 3) | (y2AcQ << 13);
                        int y2Last = DecodeBlockFast(ref tok, ref tVal, ref tRm1, ref tBits, ref y2ProbsRef, ref y2PredRef, 0, leftY2NonZero + Unsafe.Add(ref topY2Ref, mbx), y2Meta);
                        bool hasY2Array = false;
                        int y2DcConst = 0;
                        if (y2Last > 0)
                        {
                            leftY2NonZero = 1;
                            Unsafe.Add(ref topY2Ref, mbx) = 1;
                            InverseWht4x4(y2Pred);
                            hasY2Array = true;
                            y2NeedsClear = true;
                        }
                        else if (y2Last == 0)
                        {
                            leftY2NonZero = 1;
                            Unsafe.Add(ref topY2Ref, mbx) = 1;
                            y2DcConst = (y2PredRef + 3) >> 3;
                            y2PredRef = 0;
                        }
                        else
                        {
                            leftY2NonZero = 0;
                            Unsafe.Add(ref topY2Ref, mbx) = 0;
                        }

                        Predict16x16(ref yPlaneRef, yStride, yBaseX, yBaseY, yMode);
                        int yMetaBase = (1 << 2) | (yDcQ << 3) | (yAcQ << 13);
                        mbNonZero |= DecodeLuma16x16(
                            ref tok, ref tVal, ref tRm1, ref tBits, ref coeffProbsRef, yMetaBase,
                            ref yPlaneRef, yStride, yBaseX, yBaseY,
                            hasY2Array, ref y2PredRef, y2DcConst,
                            ref leftYRef, ref Unsafe.Add(ref topYRef, mbx4), ref blkRef);

                        int uvMetaBase = (uvDcQ << 3) | (uvAcQ << 13);
                        Predict8x8(ref uPlaneRef, cStride, cBaseX, cBaseY, uvMode);
                        Predict8x8(ref vPlaneRef, cStride, cBaseX, cBaseY, uvMode);
                        int mbx2 = mbx * 2;
                        mbNonZero |= DecodeChromaPlane(ref tok, ref tVal, ref tRm1, ref tBits, ref uvProbsRef, uvMetaBase, ref uPlaneRef, cStride, cBaseX, cBaseY, ref leftURef, ref Unsafe.Add(ref topURef, mbx2), ref blkRef);
                        mbNonZero |= DecodeChromaPlane(ref tok, ref tVal, ref tRm1, ref tBits, ref uvProbsRef, uvMetaBase, ref vPlaneRef, cStride, cBaseX, cBaseY, ref leftVRef, ref Unsafe.Add(ref topVRef, mbx2), ref blkRef);
                    }

                    Unsafe.Add(ref curRowInfoRef, mbx) = new WebPLossyVp8MacroblockFilterInfo
                    {
                        SegId = (byte)segId,
                        YMode = (byte)yMode,
                        HasNonZeroCoeffs = mbNonZero
                    };
                }

                tok._value = tVal;
                tok._rm1 = tRm1;
                tok._bitCount = tBits;
                if (singlePartition) singleTok = tok;
                else partStates![pIdx] = tok.SaveState();

                // 延遲 1 列套用迴圈濾波並立即將已定稿之列轉為 RGBA，使 Y/U/V 像素保持熱於 L1/L2 快取（100% 符合 RFC 6386 §15 相依性）
                if (pipeline is not null)
                {
                    pipeline.Publish(mby + 1);
                }
                else if (mby > 0)
                {
                    if (lfPrepared.Enabled)
                    {
                        Span<WebPLossyVp8MacroblockFilterInfo> prevRowInfos = mbFilterInfos.Slice(((mby - 1) & 1) * mbW, mbW);
                        WebPLossyVp8LoopFilter.ApplyRow(in lfPrepared, prevRowInfos, mbW, mby - 1, yPlane, yStride, uPlane, vPlane, cStride);
                    }
                    if (!deferYuvForSmallFrame)
                    {
                        int convEnd = Math.Min(height, (16 * (mby - 1)) + 8);
                        ConvertVp8Yuv420RowsToRgba(nextRgbaRow, convEnd, width, height, yPlane, yStride, uPlane, cStride, vPlane, cStride, rgba, hasTailPadding: true);
                        nextRgbaRow = convEnd;
                    }
                }
            }

            if (pipeline is not null)
            {
                pipeline.Join();
            }
            else
            {
                if (lfPrepared.Enabled)
                {
                    Span<WebPLossyVp8MacroblockFilterInfo> lastRowInfos = mbFilterInfos.Slice(((mbH - 1) & 1) * mbW, mbW);
                    WebPLossyVp8LoopFilter.ApplyRow(in lfPrepared, lastRowInfos, mbW, mbH - 1, yPlane, yStride, uPlane, vPlane, cStride);
                }
                ConvertVp8Yuv420RowsToRgba(nextRgbaRow, height, width, height, yPlane, yStride, uPlane, cStride, vPlane, cStride, rgba, hasTailPadding: true);
            }

            image = reusableRgba is null ? new RgbaImage(width, height, rgba, hasNonOpaqueAlpha: false) : null;
            return true;
        }
        finally
        {
            pipeline?.CancelAndWait();
            if (rentedCoeffProbs is not null) ArrayPool<byte>.Shared.Return(rentedCoeffProbs);
            if (rentedPlanes is not null) ArrayPool<byte>.Shared.Return(rentedPlanes);
            if (rentedTop is not null) ArrayPool<byte>.Shared.Return(rentedTop);
            if (rentedFilterInfos is not null) ArrayPool<WebPLossyVp8MacroblockFilterInfo>.Shared.Return(rentedFilterInfos);
        }
    }

    private static bool DecodeLumaBPred(
        ref BoolDecoder tok, ref ulong lVal, ref uint lRm1, ref int lBits, ref byte bPredYProbsRef, int yMetaBase,
        ref byte yPlaneRef, int yStride, int yBaseX, int yBaseY,
        ref byte bModesRef, ref byte leftYRef, ref byte topYMbRef, ref short blkRef)
    {
        bool anyNonZero = false;

        for (int by = 0; by < 4; by++)
        {
            int by4 = by * 4;
            int py = yBaseY + by4;
            byte leftNz = Unsafe.Add(ref leftYRef, by);
            for (int bx = 0; bx < 4; bx++)
            {
                int px = yBaseX + (bx * 4);
                Predict4x4(ref yPlaneRef, yStride, px, py, Unsafe.Add(ref bModesRef, by4 + bx));
                int ctx = leftNz + Unsafe.Add(ref topYMbRef, bx);
                int lastIdx = DecodeBlockFast(ref tok, ref lVal, ref lRm1, ref lBits, ref bPredYProbsRef, ref blkRef, 0, ctx, yMetaBase);
                if (lastIdx >= 0)
                {
                    anyNonZero = true;
                    leftNz = 1;
                    Unsafe.Add(ref topYMbRef, bx) = 1;
                    if (lastIdx > 0)
                    {
                        AddIdct4x4Sparse(lastIdx, ref blkRef, ref yPlaneRef, yStride, px, py);
                    }
                    else
                    {
                        AddDcOnly4x4(blkRef, ref yPlaneRef, yStride, px, py);
                        blkRef = 0;
                    }
                }
                else
                {
                    leftNz = 0;
                    Unsafe.Add(ref topYMbRef, bx) = 0;
                }
            }
            Unsafe.Add(ref leftYRef, by) = leftNz;
        }

        return anyNonZero;
    }

    private static bool DecodeLuma16x16(
        ref BoolDecoder tok, ref ulong lVal, ref uint lRm1, ref int lBits, ref byte coeffProbsRef, int yMetaBase,
        ref byte yPlaneRef, int yStride, int yBaseX, int yBaseY,
        bool hasY2Array, ref short y2PredRef, int y2DcConst,
        ref byte leftYRef, ref byte topYMbRef, ref short blkRef)
    {
        bool anyNonZero = false;

        for (int by = 0; by < 4; by++)
        {
            int by4 = by * 4;
            int py = yBaseY + by4;
            byte leftNz = Unsafe.Add(ref leftYRef, by);
            for (int bx = 0; bx < 4; bx++)
            {
                int px = yBaseX + (bx * 4);
                int ctx = leftNz + Unsafe.Add(ref topYMbRef, bx);
                int lastIdx = DecodeBlockFast(ref tok, ref lVal, ref lRm1, ref lBits, ref coeffProbsRef, ref blkRef, 1, ctx, yMetaBase);
                int dcVal = hasY2Array ? Unsafe.Add(ref y2PredRef, by4 + bx) : y2DcConst;
                if (lastIdx > 0)
                {
                    anyNonZero = true;
                    leftNz = 1;
                    Unsafe.Add(ref topYMbRef, bx) = 1;
                    blkRef = (short)dcVal;
                    AddIdct4x4Sparse(lastIdx, ref blkRef, ref yPlaneRef, yStride, px, py);
                }
                else
                {
                    leftNz = 0;
                    Unsafe.Add(ref topYMbRef, bx) = 0;
                    if (dcVal != 0)
                    {
                        anyNonZero = true;
                        AddDcOnly4x4(dcVal, ref yPlaneRef, yStride, px, py);
                    }
                }
            }
            Unsafe.Add(ref leftYRef, by) = leftNz;
        }

        return anyNonZero;
    }

    private static bool DecodeChromaPlane(
        ref BoolDecoder tok, ref ulong lVal, ref uint lRm1, ref int lBits, ref byte uvProbsRef, int uvMetaBase,
        ref byte planeRef, int stride, int baseX, int baseY, ref byte leftNzRef, ref byte topNzMbRef, ref short blkRef)
    {
        bool anyNonZero = false;

        for (int by = 0; by < 2; by++)
        {
            int py = baseY + (by * 4);
            byte leftNz = Unsafe.Add(ref leftNzRef, by);
            for (int bx = 0; bx < 2; bx++)
            {
                int ctx = leftNz + Unsafe.Add(ref topNzMbRef, bx);
                int lastIdx = DecodeBlockFast(ref tok, ref lVal, ref lRm1, ref lBits, ref uvProbsRef, ref blkRef, 0, ctx, uvMetaBase);
                if (lastIdx >= 0)
                {
                    anyNonZero = true;
                    leftNz = 1;
                    Unsafe.Add(ref topNzMbRef, bx) = 1;
                    if (lastIdx > 0)
                    {
                        AddIdct4x4Sparse(lastIdx, ref blkRef, ref planeRef, stride, baseX + (bx * 4), py);
                    }
                    else
                    {
                        AddDcOnly4x4(blkRef, ref planeRef, stride, baseX + (bx * 4), py);
                        blkRef = 0;
                    }
                }
                else
                {
                    leftNz = 0;
                    Unsafe.Add(ref topNzMbRef, bx) = 0;
                }
            }
            Unsafe.Add(ref leftNzRef, by) = leftNz;
        }

        return anyNonZero;
    }

    private struct Vp8Header
    {
        public bool SegEnabled;
        public bool SegUpdateMap;
        public bool SegAbsDelta;
        public InlineSByte4 SegQuantDeltas;
        public InlineByte4 SegProbs;
        public bool HasSkipProb;
        public byte SkipProb;
        public byte[] CoeffProbs;
        public int BaseQ;
        public int Y1DcDelta;
        public int Y2DcDelta;
        public int Y2AcDelta;
        public int UvDcDelta;
        public int UvAcDelta;
        public int FilterType;
        public int LoopFilterLevel;
        public int SharpnessLevel;
        public bool LfDeltaEnabled;
        public int RefLfDelta0;
        public int ModeLfDelta0;
        public InlineInt4 SegLfDeltas;

        public WebPLossyVp8LoopFilterParams ToLoopFilterParams() => new()
        {
            FilterType = FilterType,
            Level = LoopFilterLevel,
            Sharpness = SharpnessLevel,
            LfDeltaEnabled = LfDeltaEnabled,
            RefLfDelta0 = RefLfDelta0,
            ModeLfDelta0 = ModeLfDelta0,
            SegEnabled = SegEnabled,
            SegAbsDelta = SegAbsDelta,
            SegLfDeltas = SegLfDeltas
        };

        public readonly (int YDc, int YAc, int Y2Dc, int Y2Ac, int UvDc, int UvAc) GetQuantizers(int seg)
        {
            int q = BaseQ;
            if (SegEnabled)
            {
                int delta = SegQuantDeltas[seg & 3];
                q = SegAbsDelta ? delta : BaseQ + delta;
            }
            q = Math.Clamp(q, 0, 127);
            return (
                DcQ[Math.Clamp(q + Y1DcDelta, 0, 127)],
                AcQ[q],
                DcQ[Math.Clamp(q + Y2DcDelta, 0, 127)] * 2,
                Math.Max(8, (AcQ[Math.Clamp(q + Y2AcDelta, 0, 127)] * 155) / 100),
                Math.Min(132, (int)DcQ[Math.Clamp(q + UvDcDelta, 0, 127)]),
                Math.Max(8, (int)AcQ[Math.Clamp(q + UvAcDelta, 0, 127)]));
        }
    }

    private static bool ParseFrameHeader(
        ref BoolDecoder br,
        ReadOnlySpan<byte> rest,
        out Vp8Header hdr,
        out byte[]? rentedCoeffProbs,
        out (int Offset, int Length)[]? multiParts,
        out (int Offset, int Length) firstPart)
    {
        rentedCoeffProbs = null;
        _ = br.ReadBits(1);
        _ = br.ReadBits(1);
        bool segEnabled = br.ReadBool(128) == 1;
        bool segUpdateMap = false;
        bool segAbsDelta = false;
        InlineSByte4 segQuantDeltas = default;
        InlineByte4 segProbs = default;
        segProbs[0] = 255; segProbs[1] = 255; segProbs[2] = 255;
        InlineInt4 segLfDeltas = default;
        if (segEnabled)
        {
            segUpdateMap = br.ReadBool(128) == 1;
            bool segUpdateData = br.ReadBool(128) == 1;
            if (segUpdateData)
            {
                segAbsDelta = br.ReadBool(128) == 1;
                for (int i = 0; i < 4; i++)
                {
                    if (br.ReadBool(128) == 1) segQuantDeltas[i] = (sbyte)br.ReadSignedBits(7);
                }
                for (int i = 0; i < 4; i++) if (br.ReadBool(128) == 1) segLfDeltas[i] = br.ReadSignedBits(6);
            }
            if (segUpdateMap)
            {
                for (int i = 0; i < 3; i++) segProbs[i] = br.ReadBool(128) == 1 ? (byte)br.ReadBits(8) : (byte)255;
            }
        }

        int filterType = br.ReadBool(128);
        int loopFilterLevel = br.ReadBits(6);
        int sharpnessLevel = br.ReadBits(3);
        int refLfDelta0 = 0;
        int modeLfDelta0 = 0;
        bool lfDeltaEnabled = br.ReadBool(128) == 1;
        if (lfDeltaEnabled)
        {
            if (br.ReadBool(128) == 1)
            {
                for (int i = 0; i < 4; i++) { if (br.ReadBool(128) == 1) { int v = br.ReadSignedBits(6); if (i == 0) refLfDelta0 = v; } }
                for (int i = 0; i < 4; i++) { if (br.ReadBool(128) == 1) { int v = br.ReadSignedBits(6); if (i == 0) modeLfDelta0 = v; } }
            }
        }

        int log2Parts = br.ReadBits(2);
        int partCount = 1 << log2Parts;
        int partHeaderBytes = (partCount - 1) * 3;
        if (partHeaderBytes > rest.Length)
        {
            hdr = default;
            multiParts = null;
            firstPart = default;
            return false;
        }

        if (partCount == 1)
        {
            multiParts = null;
            firstPart = (0, rest.Length);
        }
        else
        {
            multiParts = new (int Offset, int Length)[partCount];
            int pOff = partHeaderBytes;
            for (int i = 0; i < partCount - 1; i++)
            {
                int len = rest[i * 3] | (rest[(i * 3) + 1] << 8) | (rest[(i * 3) + 2] << 16);
                if (pOff + len > rest.Length)
                {
                    hdr = default;
                    firstPart = default;
                    return false;
                }
                multiParts[i] = (pOff, len);
                pOff += len;
            }
            multiParts[partCount - 1] = (pOff, rest.Length - pOff);
            firstPart = multiParts[0];
        }

        int baseQ = br.ReadBits(7);
        int y1Dc = br.ReadBool(128) == 1 ? br.ReadSignedBits(4) : 0;
        int y2Dc = br.ReadBool(128) == 1 ? br.ReadSignedBits(4) : 0;
        int y2Ac = br.ReadBool(128) == 1 ? br.ReadSignedBits(4) : 0;
        int uvDc = br.ReadBool(128) == 1 ? br.ReadSignedBits(4) : 0;
        int uvAc = br.ReadBool(128) == 1 ? br.ReadSignedBits(4) : 0;

        _ = br.ReadBool(128);

        // 暫存器駐留高速掃描 1056 個係數更新機率：連續 prob==255 區段以 O(1) 單次減法跳過，僅實際更新時才 CoW 複製預設表。
        byte[] coeffProbs = DefaultCoeffProbs;
        ulong val = br._value;
        uint rm1 = br._rm1;
        int bits = br._bitCount;
        ref byte updBase = ref MemoryMarshal.GetArrayDataReference(CoeffUpdateProbs);
        ref byte runBase = ref MemoryMarshal.GetArrayDataReference(WebPVp8Tables.CoeffUpdateRun255);
        int updLen = CoeffUpdateProbs.Length;
        for (int i = 0; i < updLen;)
        {
            int run255 = Unsafe.Add(ref runBase, i);
            if (run255 > 0)
            {
                uint top = (uint)(val >> 56);
                int maxZero = (int)rm1 - (int)(top > 127u ? top : 127u);
                if (maxZero > 0)
                {
                    int step = run255 < maxZero ? run255 : maxZero;
                    rm1 -= (uint)step;
                    i += step;
                    continue;
                }
            }

            uint prob = Unsafe.Add(ref updBase, i);
            uint s = (rm1 * prob) >> 8;
            uint topByte = (uint)(val >> 56);
            if (topByte <= s)
            {
                if (s >= 127u)
                {
                    rm1 = s;
                }
                else
                {
                    uint nr = s + 1u;
                    int shift = BitOperations.LeadingZeroCount(nr) - 24;
                    rm1 = (nr << shift) - 1u;
                    val <<= shift;
                    bits -= shift;
                    if (bits < 0) br.Refill56(ref val, ref bits);
                }
                i++;
            }
            else
            {
                uint split = s + 1u;
                uint nr = rm1 - s;
                val -= (ulong)split << 56;
                int shift = BitOperations.LeadingZeroCount(nr) - 24;
                rm1 = (nr << shift) - 1u;
                val <<= shift;
                bits -= shift;
                if (bits < 0) br.Refill56(ref val, ref bits);

                if (rentedCoeffProbs is null)
                {
                    rentedCoeffProbs = ArrayPool<byte>.Shared.Rent(DefaultCoeffProbs.Length);
                    DefaultCoeffProbs.CopyTo(rentedCoeffProbs, 0);
                    coeffProbs = rentedCoeffProbs;
                }
                coeffProbs[i] = (byte)ReadBits8Local(ref br, ref val, ref rm1, ref bits);
                i++;
            }
        }

        bool hasSkip = ReadBitLocal56(ref br, ref val, ref rm1, ref bits, 128) == 1;
        byte skipProb = hasSkip ? (byte)ReadBits8Local(ref br, ref val, ref rm1, ref bits) : (byte)0;
        br._value = val;
        br._rm1 = rm1;
        br._bitCount = bits;

        hdr = new Vp8Header
        {
            SegEnabled = segEnabled,
            SegUpdateMap = segUpdateMap,
            SegAbsDelta = segAbsDelta,
            SegQuantDeltas = segQuantDeltas,
            SegProbs = segProbs,
            HasSkipProb = hasSkip,
            SkipProb = skipProb,
            CoeffProbs = coeffProbs,
            BaseQ = baseQ,
            Y1DcDelta = y1Dc,
            Y2DcDelta = y2Dc,
            Y2AcDelta = y2Ac,
            UvDcDelta = uvDc,
            UvAcDelta = uvAc,
            FilterType = filterType,
            LoopFilterLevel = loopFilterLevel,
            SharpnessLevel = sharpnessLevel,
            LfDeltaEnabled = lfDeltaEnabled,
            RefLfDelta0 = refLfDelta0,
            ModeLfDelta0 = modeLfDelta0,
            SegLfDeltas = segLfDeltas
        };
        return true;
    }
}
