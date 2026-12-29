using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>AV1 編碼結果中繼資料（供容器層封裝 <c>colr</c> 與 <c>av1C</c> 使用，與 ISOBMFF 完全解耦）。</summary>
internal readonly record struct Av1EncodedMetadata(
    int Profile,
    int BitDepth,
    bool Monochrome,
    int SubsamplingX,
    int SubsamplingY,
    int ChromaSamplePosition,
    ushort ColorPrimaries,
    ushort TransferCharacteristics,
    ushort MatrixCoefficients,
    bool FullRange,
    byte[] SequenceHeaderObu);

/// <summary>
/// 純託管 AV1 規格合規幀內（Intra）編碼器（僅輸出純 OBU 位元串與 <c>av1C</c> 設定記錄，與 ISOBMFF 容器完全解耦）：
/// <list type="bullet">
/// <item><b>無損（quality ≥ 100）</b>：Profile 1、8-bit 4:4:4 Identity RGB、4×4 可逆 WHT。</item>
/// <item><b>有損（quality &lt; 100）</b>：Profile 0、8-bit 4:2:0 BT.601 Full Range、closed-loop DCT-II（支援可選內部 <c>superresDenom</c>）。</item>
/// <item><b>Alpha 輔助圖層</b>：Profile 0、8-bit Monochrome 無損 4×4 WHT。</item>
/// </list>
/// </summary>
internal static partial class Av1IntraEncoder
{
    [System.ThreadStatic] private static byte[]? t_encY, t_encU, t_encV, t_encTiles;
    private static byte[] RentTls(ref byte[]? slot, int need)
    {
        byte[]? b = slot;
        if (b is not null && b.Length >= need) { slot = null; return b; }
        return ArrayPool<byte>.Shared.Rent(need);
    }
    private static void ReturnTls(ref byte[]? slot, byte[] b)
    {
        if (b.Length <= 4 * 1024 * 1024 && slot is null) { slot = b; return; }
        ArrayPool<byte>.Shared.Return(b);
    }
    private const ushort PrimariesBt709 = 1;
    private const ushort TransferSrgb = 13;
    private const ushort MatrixIdentity = 0;
    private const ushort MatrixBt601 = 6;
    private const ushort MatrixUnspecified = 2;

    /// <summary>將 RGBA8888 影像編碼為標準 AV1 OBU 位元串（<c>TD + SeqHdr + Frame</c>）。</summary>
    public static byte[] EncodeRgbaToObuStream(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int quality,
        out byte[] av1C,
        out Av1EncodedMetadata meta,
        int superresDenom = 8,
        bool stillPicture = true)
    {
        if (width <= 0 || height <= 0 || width > 65536 || height > 65536)
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be in [1..65536].");
        if ((long)width * height * 4L > rgba.Length)
            throw new ArgumentException("RGBA buffer is too small.", nameof(rgba));

        bool lossless = quality >= 100;
        bool useSuperres = !lossless && superresDenom is > 8 and <= 16 && width >= 16;
        int effDenom = useSuperres ? superresDenom : 8;
        int codedW = useSuperres
            ? Math.Max(((width * 8) + (effDenom >> 1)) / effDenom, Math.Min(16, width))
            : width;

        int profile = lossless ? 1 : 0;
        int subX = lossless ? 0 : 1;
        int subY = lossless ? 0 : 1;
        ushort matrix = lossless ? MatrixIdentity : MatrixBt601;
        int baseQIdx = lossless ? 0 : Av1ForwardTransform.QualityToBaseQIdx(quality);

        // Allocate padded encoding planes (aligned to 64x64 superblock multiples)
        int bw4 = ((codedW + 7) >> 3) << 1;
        int bh4 = ((height + 7) >> 3) << 1;
        int sbCols = (bw4 + 15) >> 4;
        int sbRows = (bh4 + 15) >> 4;
        ComputeUniformTiling(sbCols, sbRows, out int tileColsLog2, out int tileRowsLog2, out int tileCols, out int tileRows, out int tileWSb, out int tileHSb); //
        // multi-tile enabled
        
        int strideY = sbCols * 64;
        int hY = sbRows * 64;
        int strideUv = (strideY + subX) >> subX;
        int hUv = (hY + subY) >> subY;

        byte[] origY = RentTls(ref t_encY, strideY * hY);
        byte[] origU = RentTls(ref t_encU, strideUv * hUv);
        byte[] origV = RentTls(ref t_encV, strideUv * hUv);
        try
        {
            ConvertRgbaToPlanes(rgba, width, height, codedW, lossless, origY, origU, origV, strideY, strideUv, hY, hUv);

            Span<byte> seqPayBuf = stackalloc byte[64];
            ReadOnlySpan<byte> seqPayload = WriteSequenceHeaderPayload(
                seqPayBuf, width, height, profile, mono: false, subX, subY,
                PrimariesBt709, TransferSrgb, matrix, fullRange: true, enableSuperres: useSuperres, stillPicture: stillPicture);
            Span<byte> seqObuBuf = stackalloc byte[80];
            int seqObuLen = Av1ObuReader.WriteObuInto(Av1ObuReader.SequenceHeader, seqPayload, seqObuBuf);
            byte[] seqObu = seqObuBuf[..seqObuLen].ToArray();

            Span<byte> frameHdrBuf = stackalloc byte[64];
            ReadOnlySpan<byte> frameHdrBytes = WriteFrameHeaderBytes(
                frameHdrBuf, width, height, codedW, profile, mono: false, baseQIdx, lossless,
                enableSuperres: useSuperres, superresDenom: effDenom, sbCols, sbRows, tileColsLog2, tileRowsLog2, stillPicture: stillPicture);

            byte[] rentedTiles = RentTls(ref t_encTiles, lossless ? Math.Max(4096, width * height * 4) : Math.Max(1024, (width * height) / 4));
            byte[] obuStream;
            try
            {
                int tileLen = EncodeTileGridIntoPooled(
                    ref rentedTiles, 0, sbCols, sbRows, tileCols, tileRows, tileWSb, tileHSb,
                    origY, origU, origV, strideY, strideUv, hY, hUv,
                    bw4, bh4, subX, subY, isMono: false, baseQIdx, lossless);
                obuStream = AssembleObuStreamSpan(seqObu, frameHdrBytes, rentedTiles.AsSpan(0, tileLen));
            }
            finally
            {
                ReturnTls(ref t_encTiles, rentedTiles);
            }

            av1C = BuildAv1C(profile, bitDepth: 8, mono: false, subX, subY, chromaPos: 0, seqObu);
            meta = new Av1EncodedMetadata(
                profile, 8, false, subX, subY, 0,
                PrimariesBt709, TransferSrgb, matrix, true, seqObu);
            return obuStream;
        }
        finally
        {
            ReturnTls(ref t_encV, origV);
            ReturnTls(ref t_encU, origU);
            ReturnTls(ref t_encY, origY);
        }
    }

    /// <summary>零堆積配置編碼 RGBA8888 為池化 AV1 OBU 位元串與堆疊 <c>av1C</c>（由呼叫端歸還 <paramref name="rentedObu"/>）。</summary>
    public static int EncodeRgbaToPooledObu(
        ReadOnlySpan<byte> rgba, int width, int height, int quality,
        Span<byte> av1CDst, out int av1CLen,
        out ushort primaries, out ushort transfer, out ushort matrixOut, out bool fullRangeOut,
        out byte[] rentedObu, int superresDenom = 8)
    {
        if (width <= 0 || height <= 0 || width > 65536 || height > 65536)
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be in [1..65536].");
        if ((long)width * height * 4L > rgba.Length)
            throw new ArgumentException("RGBA buffer is too small.", nameof(rgba));

        bool lossless = quality >= 100;
        bool useSuperres = !lossless && superresDenom is > 8 and <= 16 && width >= 16;
        int effDenom = useSuperres ? superresDenom : 8;
        int codedW = useSuperres ? Math.Max(((width * 8) + (effDenom >> 1)) / effDenom, Math.Min(16, width)) : width;
        int profile = lossless ? 1 : 0;
        int subX = lossless ? 0 : 1;
        int subY = lossless ? 0 : 1;
        ushort matrix = lossless ? MatrixIdentity : MatrixBt601;
        int baseQIdx = lossless ? 0 : Av1ForwardTransform.QualityToBaseQIdx(quality);

        int bw4 = ((codedW + 7) >> 3) << 1;
        int bh4 = ((height + 7) >> 3) << 1;
        int sbCols = (bw4 + 15) >> 4;
        int sbRows = (bh4 + 15) >> 4;
        ComputeUniformTiling(sbCols, sbRows, out int tileColsLog2, out int tileRowsLog2, out int tileCols, out int tileRows, out int tileWSb, out int tileHSb);

        int strideY = sbCols * 64, hY = sbRows * 64;
        int strideUv = (strideY + subX) >> subX, hUv = (hY + subY) >> subY;
        byte[] origY = RentTls(ref t_encY, strideY * hY);
        byte[] origU = RentTls(ref t_encU, strideUv * hUv);
        byte[] origV = RentTls(ref t_encV, strideUv * hUv);
        try
        {
            ConvertRgbaToPlanes(rgba, width, height, codedW, lossless, origY, origU, origV, strideY, strideUv, hY, hUv);
            Span<byte> seqPayBuf = stackalloc byte[64];
            ReadOnlySpan<byte> seqPayload = WriteSequenceHeaderPayload(seqPayBuf, width, height, profile, false, subX, subY, PrimariesBt709, TransferSrgb, matrix, true, useSuperres, true);
            Span<byte> seqObu = stackalloc byte[80];
            int seqObuLen = Av1ObuReader.WriteObuInto(Av1ObuReader.SequenceHeader, seqPayload, seqObu);

            Span<byte> frameHdrBuf = stackalloc byte[64];
            ReadOnlySpan<byte> frameHdr = WriteFrameHeaderBytes(frameHdrBuf, width, height, codedW, profile, false, baseQIdx, lossless, useSuperres, effDenom, sbCols, sbRows, tileColsLog2, tileRowsLog2, true);

            byte[] rentedTiles = RentTls(ref t_encTiles, lossless ? Math.Max(4096, width * height * 4) : Math.Max(1024, (width * height) / 4));
            try
            {
                int tileLen = EncodeTileGridIntoPooled(ref rentedTiles, 0, sbCols, sbRows, tileCols, tileRows, tileWSb, tileHSb, origY, origU, origV, strideY, strideUv, hY, hUv, bw4, bh4, subX, subY, false, baseQIdx, lossless);
                int fLen = frameHdr.Length + tileLen;
                Span<byte> fhObu = stackalloc byte[10];
                int fhObuLen = Av1ObuReader.WriteObuHeader(Av1ObuReader.Frame, fLen, fhObu);
                int totalObu = 2 + seqObuLen + fhObuLen + fLen;
                rentedObu = ArrayPool<byte>.Shared.Rent(totalObu);
                rentedObu[0] = 18; rentedObu[1] = 0;
                seqObu[..seqObuLen].CopyTo(rentedObu.AsSpan(2));
                fhObu[..fhObuLen].CopyTo(rentedObu.AsSpan(2 + seqObuLen));
                frameHdr.CopyTo(rentedObu.AsSpan(2 + seqObuLen + fhObuLen));
                rentedTiles.AsSpan(0, tileLen).CopyTo(rentedObu.AsSpan(2 + seqObuLen + fhObuLen + frameHdr.Length));
                av1CLen = WriteAv1CInto(av1CDst, profile, 8, false, subX, subY, 0, seqObu[..seqObuLen]);
                primaries = PrimariesBt709; transfer = TransferSrgb; matrixOut = matrix; fullRangeOut = true;
                return totalObu;
            }
            finally
            {
                ReturnTls(ref t_encTiles, rentedTiles);
            }
        }
        finally
        {
            ReturnTls(ref t_encV, origV);
            ReturnTls(ref t_encU, origU);
            ReturnTls(ref t_encY, origY);
        }
    }

    /// <summary>將 RGBA8888 影像的 Alpha 通道編碼為單色無損 AV1 OBU 位元串。</summary>
    public static byte[] EncodeAlphaToObuStream(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        out byte[] av1C,
        bool stillPicture = true)
    {
        if (width <= 0 || height <= 0 || width > 65536 || height > 65536)
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be in [1..65536].");
        if ((long)width * height * 4L > rgba.Length)
            throw new ArgumentException("RGBA buffer is too small.", nameof(rgba));

        int bw4 = ((width + 7) >> 3) << 1;
        int bh4 = ((height + 7) >> 3) << 1;
        int sbCols = (bw4 + 15) >> 4;
        int sbRows = (bh4 + 15) >> 4;
        ComputeUniformTiling(sbCols, sbRows, out int tileColsLog2, out int tileRowsLog2, out int tileCols, out int tileRows, out int tileWSb, out int tileHSb); //
        // multi-tile enabled
        
        int strideY = sbCols * 64;
        int hY = sbRows * 64;

        byte[] origY = RentTls(ref t_encY, strideY * hY);
        try
        {
            for (int y = 0; y < height; y++)
            {
                int dstRow = y * strideY;
                int srcRow = y * width * 4;
                for (int x = 0; x < width; x++)
                    origY[dstRow + x] = rgba[srcRow + (x * 4) + 3];
                byte edge = origY[dstRow + width - 1];
                for (int x = width; x < strideY; x++)
                    origY[dstRow + x] = edge;
            }
            for (int y = height; y < hY; y++)
                origY.AsSpan((height - 1) * strideY, strideY).CopyTo(origY.AsSpan(y * strideY, strideY));

            byte[] seqPayload = BuildSequenceHeaderPayload(
                width, height, profile: 0, mono: true, subX: 1, subY: 1,
                PrimariesBt709, TransferSrgb, MatrixUnspecified, fullRange: true, enableSuperres: false, stillPicture: stillPicture);
            byte[] seqObu = Av1ObuReader.WrapObu(Av1ObuReader.SequenceHeader, seqPayload);

            byte[] frameHdrBytes = BuildFrameHeaderBytes(
                width, height, width, profile: 0, mono: true, baseQIdx: 0, lossless: true,
                enableSuperres: false, superresDenom: 8, sbCols, sbRows, tileColsLog2, tileRowsLog2, stillPicture: stillPicture);

            byte[] tileBytes = EncodeTileGrid(sbCols, sbRows, tileCols, tileRows, tileWSb, tileHSb, 
                origY, null, null, strideY, 0, hY, 0,
                bw4, bh4, subX: 1, subY: 1, isMono: true, baseQIdx: 0, lossless: true);

            av1C = BuildAv1C(profile: 0, bitDepth: 8, mono: true, subX: 1, subY: 1, chromaPos: 0, seqObu);
            return AssembleObuStream(seqObu, frameHdrBytes, tileBytes);
        }
        finally
        {
            ReturnTls(ref t_encY, origY);
        }
    }

    /// <summary>建立標準 <c>OBU_SEQUENCE_HEADER</c> 位元組（含 OBU header 與 LEB128 長度）。</summary>
    public static byte[] BuildSequenceHeaderObu(int width, int height, bool mono)
    {
        byte[] payload = BuildSequenceHeaderPayload(
            width, height, profile: 0, mono, subX: 1, subY: 1,
            PrimariesBt709, TransferSrgb, mono ? MatrixUnspecified : MatrixBt601, fullRange: true, enableSuperres: false);
        return Av1ObuReader.WrapObu(Av1ObuReader.SequenceHeader, payload);
    }

    /// <summary>建立 AV1-in-ISOBMFF <c>av1C</c> 設定記錄（4-byte header + Sequence Header OBU）。</summary>
    private static void ComputeUniformTiling(int sbCols, int sbRows, out int lc, out int lr, out int tileCols, out int tileRows, out int tileWSb, out int tileHSb) { int maxW = Av1Constants.MaxTileWidth >> 6, maxA = Av1Constants.MaxTileArea >> 12; lc = Av1Constants.TileLog2(maxW, sbCols); int maxLc = Av1Constants.TileLog2(1, Math.Min(sbCols, Av1Constants.MaxTileCols)), maxLr = Av1Constants.TileLog2(1, Math.Min(sbRows, Av1Constants.MaxTileRows)); int minTiles = Math.Max(lc, Av1Constants.TileLog2(maxA, sbCols * sbRows)); lr = Math.Max(minTiles - lc, 0); if (lc > maxLc || lr > maxLr) throw new NotSupportedException("AV1 uniform tile grid limits exceeded."); tileWSb = 1 + ((sbCols - 1) >> lc); tileCols = (sbCols + tileWSb - 1) / tileWSb; tileHSb = 1 + ((sbRows - 1) >> lr); tileRows = (sbRows + tileHSb - 1) / tileHSb; }

    public static byte[] BuildAv1C(
        int profile, int bitDepth, bool mono, int subX, int subY, int chromaPos, ReadOnlySpan<byte> seqHdrObu)
    {
        byte[] av1C = GC.AllocateUninitializedArray<byte>(4 + seqHdrObu.Length);
        _ = WriteAv1CInto(av1C, profile, bitDepth, mono, subX, subY, chromaPos, seqHdrObu);
        return av1C;
    }

    public static int WriteAv1CInto(
        Span<byte> av1C, int profile, int bitDepth, bool mono, int subX, int subY, int chromaPos, ReadOnlySpan<byte> seqHdrObu)
    {
        int seqLevelIdx0 = 12;
        bool highBd = bitDepth > 8;
        bool twelveBit = bitDepth == 12;
        av1C[0] = 0x81;
        av1C[1] = (byte)(((profile & 0x7) << 5) | (seqLevelIdx0 & 0x1F));
        av1C[2] = (byte)((highBd ? 0x40 : 0) | (twelveBit ? 0x20 : 0) | (mono ? 0x10 : 0) | ((subX & 1) << 3) | ((subY & 1) << 2) | (chromaPos & 3));
        av1C[3] = 0x00;
        seqHdrObu.CopyTo(av1C.Slice(4));
        return 4 + seqHdrObu.Length;
    }

    private static byte[] AssembleObuStream(byte[] seqObu, byte[] frameHdrBytes, byte[] tileBytes) =>
        AssembleObuStreamSpan(seqObu, frameHdrBytes, tileBytes);

    private static byte[] AssembleObuStreamSpan(ReadOnlySpan<byte> seqObu, ReadOnlySpan<byte> frameHdrBytes, ReadOnlySpan<byte> tileBytes)
    {
        int f = frameHdrBytes.Length + tileBytes.Length;
        Span<byte> h = stackalloc byte[10];
        int l = Av1ObuReader.WriteObuHeader(Av1ObuReader.Frame, f, h);
        byte[] a = GC.AllocateUninitializedArray<byte>(2 + seqObu.Length + l + f);
        a[0] = 18; a[1] = 0;
        seqObu.CopyTo(a.AsSpan(2));
        h[..l].CopyTo(a.AsSpan(2 + seqObu.Length));
        frameHdrBytes.CopyTo(a.AsSpan(2 + seqObu.Length + l));
        tileBytes.CopyTo(a.AsSpan(2 + seqObu.Length + l + frameHdrBytes.Length));
        return a;
    }

    private static byte[] BuildSequenceHeaderPayload(
        int width, int height, int profile, bool mono, int subX, int subY,
        ushort primaries, ushort transfer, ushort matrix, bool fullRange, bool enableSuperres, bool stillPicture = true)
    {
        Span<byte> buf = stackalloc byte[64];
        return WriteSequenceHeaderPayload(buf, width, height, profile, mono, subX, subY, primaries, transfer, matrix, fullRange, enableSuperres, stillPicture).ToArray();
    }

    private static ReadOnlySpan<byte> WriteSequenceHeaderPayload(
        Span<byte> dst, int width, int height, int profile, bool mono, int subX, int subY,
        ushort primaries, ushort transfer, ushort matrix, bool fullRange, bool enableSuperres, bool stillPicture = true)
    {
        var bw = new Av1SpanBitWriter(dst);
        bw.WriteBits(profile, 3);
        bw.WriteBit(stillPicture ? 1 : 0); // still_picture
        bw.WriteBit(stillPicture ? 1 : 0); // reduced_still_picture_header
        if (stillPicture)
        {
            bw.WriteBits(12, 5); // seq_level_idx[0] = 5.0
        }
        else
        {
            bw.WriteBit(0); // timing_info_present_flag
            bw.WriteBit(0); // initial_display_delay_present_flag
            bw.WriteBits(0, 5); // operating_points_cnt_minus_1 = 0
            bw.WriteBits(0, 12); // operating_point_idc[0]
            bw.WriteBits(12, 5); // seq_level_idx[0] = 5.0
            bw.WriteBit(0); // seq_tier[0] (level > 7)
        }

        int wBits = Av1Constants.FloorLog2(Math.Max(1, width - 1)) + 1;
        int hBits = Av1Constants.FloorLog2(Math.Max(1, height - 1)) + 1;
        bw.WriteBits(wBits - 1, 4);
        bw.WriteBits(hBits - 1, 4);
        bw.WriteBits(width - 1, wBits);
        bw.WriteBits(height - 1, hBits);

        if (!stillPicture)
            bw.WriteBit(0); // frame_id_numbers_present_flag

        bw.WriteBit(0); // use_128x128_superblock = 0 (64x64)
        bw.WriteBit(0); // enable_filter_intra
        bw.WriteBit(0); // enable_intra_edge_filter
        if (!stillPicture)
        {
            bw.WriteBits(0, 4); // interintra, masked, warped, dual_filter
            bw.WriteBit(0); // enable_order_hint
            bw.WriteBit(1); // seq_choose_screen_content_tools (SELECT)
            bw.WriteBit(1); // seq_choose_integer_mv (SELECT)
        }
        bw.WriteBit(enableSuperres ? 1 : 0);
        bw.WriteBit(0); // enable_cdef
        bw.WriteBit(0); // enable_restoration

        bw.WriteBit(0); // high_bitdepth (8-bit)
        if (profile != 1)
            bw.WriteBit(mono ? 1 : 0);

        bw.WriteBit(1); // color_description_present_flag
        bw.WriteBits(primaries, 8);
        bw.WriteBits(transfer, 8);
        bw.WriteBits(matrix, 8);

        if (mono)
        {
            bw.WriteBit(fullRange ? 1 : 0);
        }
        else if (primaries == PrimariesBt709 && transfer == TransferSrgb && matrix == MatrixIdentity)
        {
            // Implicit full range + 4:4:4
            bw.WriteBit(0); // separate_uv_delta_q
        }
        else
        {
            bw.WriteBit(fullRange ? 1 : 0);
            if (subX != 0 && subY != 0)
                bw.WriteBits(0, 2); // chroma_sample_position = CSP_UNKNOWN (centered)
            bw.WriteBit(0); // separate_uv_delta_q
        }

        bw.WriteBit(0); // film_grain_params_present
        bw.WriteTrailingOneBit();
        return bw.WrittenSpan;
    }

    private static byte[] BuildFrameHeaderBytes(
        int upscaledW, int height, int codedW, int profile, bool mono, int baseQIdx, bool lossless,
        bool enableSuperres, int superresDenom, int sbCols, int sbRows, int lc = 0, int lr = 0, bool stillPicture = true)
    {
        Span<byte> buf = stackalloc byte[64];
        return WriteFrameHeaderBytes(buf, upscaledW, height, codedW, profile, mono, baseQIdx, lossless, enableSuperres, superresDenom, sbCols, sbRows, lc, lr, stillPicture).ToArray();
    }

    private static ReadOnlySpan<byte> WriteFrameHeaderBytes(
        Span<byte> dst, int upscaledW, int height, int codedW, int profile, bool mono, int baseQIdx, bool lossless,
        bool enableSuperres, int superresDenom, int sbCols, int sbRows, int lc = 0, int lr = 0, bool stillPicture = true)
    {
        var bw = new Av1SpanBitWriter(dst);
        if (!stillPicture)
        {
            bw.WriteBit(0); // show_existing_frame
            bw.WriteBits(0, 2); // frame_type = KEY_FRAME
            bw.WriteBit(1); // show_frame
            // error_resilient_mode implied 1 for shown KEY_FRAME
        }
        bw.WriteBit(0); // disable_cdf_update
        bw.WriteBit(0); // allow_screen_content_tools
        if (!stillPicture)
            bw.WriteBit(0); // frame_size_override_flag

        if (enableSuperres)
        {
            bw.WriteBit(1); // use_superres
            bw.WriteBits(superresDenom - 9, 3); // coded_denom
        }

        bw.WriteBit(0); // render_and_frame_size_different
        if (!stillPicture)
            bw.WriteBit(1); // disable_frame_end_update_cdf

        // tile_info(): single uniform tile
        int sbSize = 6; // log2(64)
        int maxTileWidthSb = Av1Constants.MaxTileWidth >> sbSize;
        int maxTileAreaSb = Av1Constants.MaxTileArea >> (2 * sbSize);
        int minLog2Cols = Av1Constants.TileLog2(maxTileWidthSb, sbCols);
        int maxLog2Cols = Av1Constants.TileLog2(1, Math.Min(sbCols, Av1Constants.MaxTileCols));
        int maxLog2Rows = Av1Constants.TileLog2(1, Math.Min(sbRows, Av1Constants.MaxTileRows));
        int minLog2Tiles = Math.Max(minLog2Cols, Av1Constants.TileLog2(maxTileAreaSb, sbCols * sbRows));
        int minLog2Rows = Math.Max(minLog2Tiles - minLog2Cols, 0);
        bw.WriteBit(1); // uniform_tile_spacing_flag
        if (minLog2Cols < maxLog2Cols) bw.WriteBit(0);
        if (minLog2Rows < maxLog2Rows) bw.WriteBit(0);
        if (minLog2Cols > 0 || minLog2Rows > 0)
        {
            bw.WriteBits(0, minLog2Cols + minLog2Rows); // context_update_tile_id
            bw.WriteBits(3, 2); // tile_size_bytes_minus_1 (4 bytes)
        }

        // quantization_params()
        bw.WriteBits(baseQIdx, 8);
        bw.WriteBit(0); // delta_q_y_dc present
        if (!mono)
        {
            bw.WriteBit(0); // delta_q_u_dc present
            bw.WriteBit(0); // delta_q_u_ac present
        }
        bw.WriteBit(0); // using_qmatrix

        // segmentation_params()
        bw.WriteBit(0); // segmentation_enabled

        // delta_q_params()
        if (baseQIdx != 0)
            bw.WriteBit(0); // delta_q_present

        // loop_filter_params()
        if (!lossless)
        {
            bw.WriteBits(0, 6); // loop_filter_level[0]
            bw.WriteBits(0, 6); // loop_filter_level[1]
            bw.WriteBits(0, 3); // loop_filter_sharpness
            bw.WriteBit(0); // loop_filter_delta_enabled
        }

        // cdef disabled & restoration disabled in sequence header

        // tx_mode & reduced_tx_set
        if (!lossless)
            bw.WriteBit(0); // TxMode.Largest
        bw.WriteBit(1); // reduced_tx_set

        return bw.WrittenSpan;
    }

    private static void ConvertRgbaToPlanes(
        ReadOnlySpan<byte> rgba, int srcW, int h, int codedW, bool identityRgb,
        byte[] planeY, byte[] planeU, byte[] planeV, int strideY, int strideUv, int totalHY, int totalHUv)
    {
        // Optionally horizontally resample RGBA to codedW when superres is enabled.
        byte[]? workRgba = null;
        if (codedW != srcW)
        {
            workRgba = ArrayPool<byte>.Shared.Rent(codedW * h * 4);
            for (int y = 0; y < h; y++)
            {
                int srcRow = y * srcW * 4;
                int dstRow = y * codedW * 4;
                for (int x = 0; x < codedW; x++)
                {
                    float fx = ((x + 0.5f) * srcW / codedW) - 0.5f;
                    int x0 = Math.Clamp((int)MathF.Floor(fx), 0, srcW - 1);
                    int x1 = Math.Min(x0 + 1, srcW - 1);
                    float t = Math.Clamp(fx - x0, 0f, 1f);
                    for (int c = 0; c < 4; c++)
                    {
                        float v = (rgba[srcRow + (x0 * 4) + c] * (1f - t)) + (rgba[srcRow + (x1 * 4) + c] * t);
                        workRgba[dstRow + (x * 4) + c] = (byte)Math.Clamp((int)MathF.Round(v), 0, 255);
                    }
                }
            }
        }

        try
        {
            ReadOnlySpan<byte> src = workRgba is not null ? workRgba.AsSpan(0, codedW * h * 4) : rgba;
            ref byte srcBase = ref MemoryMarshal.GetReference(src);
            ref byte yBase = ref MemoryMarshal.GetArrayDataReference(planeY);
            ref byte uBase = ref MemoryMarshal.GetArrayDataReference(planeU);
            ref byte vBase = ref MemoryMarshal.GetArrayDataReference(planeV);

            if (identityRgb)
            {
                // AV1 Identity RGB: plane 0 = G, plane 1 = B, plane 2 = R
                bool useSsse3 = Ssse3.IsSupported;
                Vector128<byte> shufG = Vector128.Create((byte)1, 5, 9, 13, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
                Vector128<byte> shufB = Vector128.Create((byte)2, 6, 10, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
                Vector128<byte> shufR = Vector128.Create((byte)0, 4, 8, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);

                for (int y = 0; y < h; y++)
                {
                    int sRow = y * codedW * 4;
                    int dRow = y * strideY;
                    int x = 0;
                    if (useSsse3)
                    {
                        for (; x + 4 <= codedW; x += 4)
                        {
                            Vector128<byte> px = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcBase, sRow + (x * 4)));
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref yBase, dRow + x), Ssse3.Shuffle(px, shufG).AsUInt32().ToScalar());
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref uBase, dRow + x), Ssse3.Shuffle(px, shufB).AsUInt32().ToScalar());
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref vBase, dRow + x), Ssse3.Shuffle(px, shufR).AsUInt32().ToScalar());
                        }
                    }
                    else if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
                    {
                        ConvertIdentityRgbRowVector128(src, sRow, planeY, planeU, planeV, dRow, codedW);
                        x = codedW;
                    }
                    for (; x < codedW; x++)
                    {
                        int o = sRow + (x * 4);
                        Unsafe.Add(ref yBase, dRow + x) = Unsafe.Add(ref srcBase, o + 1);
                        Unsafe.Add(ref uBase, dRow + x) = Unsafe.Add(ref srcBase, o + 2);
                        Unsafe.Add(ref vBase, dRow + x) = Unsafe.Add(ref srcBase, o + 0);
                    }
                    PadRow(planeY, dRow, codedW, strideY);
                    PadRow(planeU, dRow, codedW, strideY);
                    PadRow(planeV, dRow, codedW, strideY);
                }
                PadVertical(planeY, h, totalHY, strideY);
                PadVertical(planeU, h, totalHUv, strideY);
                PadVertical(planeV, h, totalHUv, strideY);
                return;
            }

            // Full-range BT.601 YUV 4:2:0 (pure integer fixed-point, zero MathF.Round)
            bool useSse = Ssse3.IsSupported && Sse41.IsSupported;
            Vector128<byte> sR = Vector128.Create((byte)0, 4, 8, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
            Vector128<byte> sG = Vector128.Create((byte)1, 5, 9, 13, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
            Vector128<byte> sB = Vector128.Create((byte)2, 6, 10, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
            Vector128<int> v19595 = Vector128.Create(19595);
            Vector128<int> v38470 = Vector128.Create(38470);
            Vector128<int> v7471 = Vector128.Create(7471);
            Vector128<int> v32768 = Vector128.Create(32768);
            Vector128<int> vZero = Vector128<int>.Zero;
            Vector128<int> v255 = Vector128.Create(255);

            int uvW = (codedW + 1) >> 1;
            int uvH = (h + 1) >> 1;
            for (int y = 0; y < h; y++)
            {
                int sRow = y * codedW * 4;
                int dRow = y * strideY;
                int x = 0;
                if (useSse)
                {
                    for (; x + 4 <= codedW; x += 4)
                    {
                        Vector128<byte> px = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcBase, sRow + (x * 4)));
                        Vector128<int> r = Sse41.ConvertToVector128Int32(Ssse3.Shuffle(px, sR));
                        Vector128<int> g = Sse41.ConvertToVector128Int32(Ssse3.Shuffle(px, sG));
                        Vector128<int> b = Sse41.ConvertToVector128Int32(Ssse3.Shuffle(px, sB));
                        Vector128<int> luma = Sse2.ShiftRightArithmetic(
                            Sse2.Add(Sse2.Add(Sse41.MultiplyLow(r, v19595), Sse41.MultiplyLow(g, v38470)), Sse2.Add(Sse41.MultiplyLow(b, v7471), v32768)), 16);
                        luma = Sse41.Min(v255, Sse41.Max(vZero, luma));
                        Vector128<ushort> u16 = Sse41.PackUnsignedSaturate(luma, luma);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref yBase, dRow + x), Sse2.PackUnsignedSaturate(u16.AsInt16(), u16.AsInt16()).AsUInt32().ToScalar());
                    }
                }
                else if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
                {
                    ConvertYuv420LumaRowVector128(src, sRow, planeY, dRow, codedW);
                    x = codedW;
                }
                for (; x < codedW; x++)
                {
                    int o = sRow + (x * 4);
                    int r = Unsafe.Add(ref srcBase, o), g = Unsafe.Add(ref srcBase, o + 1), b = Unsafe.Add(ref srcBase, o + 2);
                    int luma = ((19595 * r) + (38470 * g) + (7471 * b) + 32768) >> 16;
                    Unsafe.Add(ref yBase, dRow + x) = (byte)Math.Clamp(luma, 0, 255);
                }
                PadRow(planeY, dRow, codedW, strideY);
            }
            PadVertical(planeY, h, totalHY, strideY);

            for (int uy = 0; uy < uvH; uy++)
            {
                int y0 = uy * 2;
                int y1 = Math.Min(y0 + 1, h - 1);
                int uvRow = uy * strideUv;
                int sRow0 = y0 * codedW * 4;
                int sRow1 = y1 * codedW * 4;
                for (int ux = 0; ux < uvW; ux++)
                {
                    int x0 = ux * 2;
                    int x1 = Math.Min(x0 + 1, codedW - 1);
                    int o00 = sRow0 + (x0 * 4), o10 = sRow0 + (x1 * 4);
                    int o01 = sRow1 + (x0 * 4), o11 = sRow1 + (x1 * 4);
                    int rs = Unsafe.Add(ref srcBase, o00) + Unsafe.Add(ref srcBase, o10) + Unsafe.Add(ref srcBase, o01) + Unsafe.Add(ref srcBase, o11);
                    int gs = Unsafe.Add(ref srcBase, o00 + 1) + Unsafe.Add(ref srcBase, o10 + 1) + Unsafe.Add(ref srcBase, o01 + 1) + Unsafe.Add(ref srcBase, o11 + 1);
                    int bs = Unsafe.Add(ref srcBase, o00 + 2) + Unsafe.Add(ref srcBase, o10 + 2) + Unsafe.Add(ref srcBase, o01 + 2) + Unsafe.Add(ref srcBase, o11 + 2);
                    // Exact BT.601 full-range scaled by 4 (>> 18 instead of /4 then >> 16)
                    int cb = 128 + (((-11058 * rs) - (21710 * gs) + (32768 * bs) + 131072) >> 18);
                    int cr = 128 + (((32768 * rs) - (27439 * gs) - (5329 * bs) + 131072) >> 18);
                    Unsafe.Add(ref uBase, uvRow + ux) = (byte)Math.Clamp(cb, 0, 255);
                    Unsafe.Add(ref vBase, uvRow + ux) = (byte)Math.Clamp(cr, 0, 255);
                }
                PadRow(planeU, uvRow, uvW, strideUv);
                PadRow(planeV, uvRow, uvW, strideUv);
            }
            PadVertical(planeU, uvH, totalHUv, strideUv);
            PadVertical(planeV, uvH, totalHUv, strideUv);
        }
        finally
        {
            if (workRgba is not null) ArrayPool<byte>.Shared.Return(workRgba);
        }
    }

    private static void PadRow(byte[] plane, int rowOff, int validW, int stride)
    {
        byte edge = plane[rowOff + validW - 1];
        for (int x = validW; x < stride; x++)
            plane[rowOff + x] = edge;
    }

    private static void PadVertical(byte[] plane, int validH, int totalH, int stride)
    {
        ReadOnlySpan<byte> last = plane.AsSpan((validH - 1) * stride, stride);
        for (int y = validH; y < totalH; y++)
            last.CopyTo(plane.AsSpan(y * stride, stride));
    }
}
