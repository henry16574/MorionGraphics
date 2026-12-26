using System.Buffers;
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Hevc.Core;

/// <summary>
/// 100% 遵循 ITU-T H.265 規格之純託管 Intra 編碼器（無任何 Morion 私有簽章）：
/// <list type="bullet">
/// <item><b>無損（quality &gt;= 100）</b>：採用標準 I_PCM 8×8 CU（Main RExt 4:4:4 Identity GBR），零誤差且可直接由 <c>libde265</c> / <c>ffmpeg</c> 解碼。</item>
/// <item><b>有損（quality &lt; 100）</b>：採用標準 Main Profile 4:2:0 CABAC Intra（8×8 CU、DC/Planar/H/V 預測、DST-VII/DCT-II 正向轉換、量化與標準 <c>residual_coding()</c>）。</item>
/// </list>
/// </summary>
internal static partial class HevcSpecIntraEncoder
{
    [ThreadStatic] private static HevcCabacEncoder? t_cabac;
    [ThreadStatic] private static HevcBitWriter? t_bw;
    [ThreadStatic] private static HevcSps? t_reconSps;
    [ThreadStatic] private static HevcPps? t_reconPps;
    [ThreadStatic] private static HevcSps? t_reconMiniSps;
    [ThreadStatic] private static HevcPps? t_reconMiniPps;

    public sealed record EncodedMeta(
        byte[] HvcC,
        byte[] PrimaryBitStream,
        ushort ColorPrimaries,
        ushort TransferCharacteristics,
        ushort MatrixCoefficients,
        bool FullRange);

    public static EncodedMeta EncodeRgba(ReadOnlySpan<byte> rgba, int width, int height, int quality)
    {
        Span<byte> hvcC = stackalloc byte[384];
        int primaryLen = EncodeRgbaPooled(rgba, width, height, quality, hvcC, out int hvcCLen, out ushort cp, out ushort tc, out ushort mc, out bool fr, out byte[] rentedPrimary);
        try
        {
            return new EncodedMeta(hvcC[..hvcCLen].ToArray(), rentedPrimary.AsSpan(0, primaryLen).ToArray(), cp, tc, mc, fr);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedPrimary);
        }
    }

    public static int EncodeRgbaPooled(
        ReadOnlySpan<byte> rgba, int width, int height, int quality,
        Span<byte> hvcCDst, out int hvcCLen,
        out ushort cp, out ushort tc, out ushort mc, out bool fr,
        out byte[] rentedPrimary)
    {
        if (quality >= 100)
            return EncodeLosslessIpcMPooled(rgba, width, height, hvcCDst, out hvcCLen, out cp, out tc, out mc, out fr, out rentedPrimary);
        return EncodeLossyIntraPooled(rgba, width, height, quality, hvcCDst, out hvcCLen, out cp, out tc, out mc, out fr, out rentedPrimary);
    }

    public static EncodedMeta EncodeAlphaMonochrome(ReadOnlySpan<byte> rgba, int width, int height)
    {
        Span<byte> hvcC = stackalloc byte[384];
        int primaryLen = EncodeAlphaMonochromePooled(rgba, width, height, hvcC, out int hvcCLen, out byte[] rentedPrimary);
        try
        {
            return new EncodedMeta(hvcC[..hvcCLen].ToArray(), rentedPrimary.AsSpan(0, primaryLen).ToArray(), 1, 13, 6, true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedPrimary);
        }
    }

    public static int EncodeAlphaMonochromePooled(
        ReadOnlySpan<byte> rgba, int width, int height,
        Span<byte> hvcCDst, out int hvcCLen, out byte[] rentedPrimary)
    {
        int alignedW = Math.Max(16, (width + 15) & ~15);
        int alignedH = Math.Max(16, (height + 15) & ~15);
        int cropR = alignedW - width;
        int cropB = alignedH - height;
        bool isOdd = (width & 1) != 0 || (height & 1) != 0;
        int chromaFormatIdc = isOdd ? 3 : 1;
        int sub = isOdd ? 1 : 2;
        int yLen = alignedW * alignedH;
        int cLen = (alignedW / sub) * (alignedH / sub);

        byte[] yPlane = ArrayPool<byte>.Shared.Rent(yLen);
        byte[] cbPlane = ArrayPool<byte>.Shared.Rent(cLen);
        byte[] crPlane = ArrayPool<byte>.Shared.Rent(cLen);
        try
        {
            for (int y = 0; y < alignedH; y++)
            {
                int sy = Math.Min(y, height - 1);
                for (int x = 0; x < alignedW; x++)
                {
                    int sx = Math.Min(x, width - 1);
                    yPlane[(y * alignedW) + x] = rgba[(((sy * width) + sx) * 4) + 3];
                }
            }
            cbPlane.AsSpan(0, cLen).Fill(128);
            crPlane.AsSpan(0, cLen).Fill(128);

            return EncodeIpcMContainerPooled(
                yPlane, cbPlane, crPlane, alignedW, alignedH, cropR, cropB,
                chromaFormatIdc, profileIdc: isOdd ? 4 : 1, profileCompat: isOdd ? 0x08000000 : 0x60000000,
                matrixCoefficients: 6, fullRange: true, hvcCDst, out hvcCLen, out rentedPrimary);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(crPlane);
            ArrayPool<byte>.Shared.Return(cbPlane);
            ArrayPool<byte>.Shared.Return(yPlane);
        }
    }

    private static int EncodeLosslessIpcMPooled(
        ReadOnlySpan<byte> rgba, int width, int height,
        Span<byte> hvcCDst, out int hvcCLen,
        out ushort cp, out ushort tc, out ushort mc, out bool fr,
        out byte[] rentedPrimary)
    {
        int alignedW = Math.Max(16, (width + 15) & ~15);
        int alignedH = Math.Max(16, (height + 15) & ~15);
        int cropR = alignedW - width;
        int cropB = alignedH - height;
        int planeLen = alignedW * alignedH;
        byte[] gPlane = ArrayPool<byte>.Shared.Rent(planeLen);
        byte[] bPlane = ArrayPool<byte>.Shared.Rent(planeLen);
        byte[] rPlane = ArrayPool<byte>.Shared.Rent(planeLen);
        try
        {
            ConvertRgbaToGbr444Fast(rgba, width, height, alignedW, alignedH, gPlane, bPlane, rPlane);
            cp = 1;
            tc = 13;
            mc = 0;
            fr = true;
            return EncodeIpcMContainerPooled(
                gPlane, bPlane, rPlane, alignedW, alignedH, cropR, cropB,
                chromaFormatIdc: 3, profileIdc: 4, profileCompat: 0x08000000,
                matrixCoefficients: 0, fullRange: true, hvcCDst, out hvcCLen, out rentedPrimary);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rPlane);
            ArrayPool<byte>.Shared.Return(bPlane);
            ArrayPool<byte>.Shared.Return(gPlane);
        }
    }

    private static int EncodeIpcMContainerPooled(
        byte[] yPlane, byte[] cbPlane, byte[] crPlane,
        int alignedW, int alignedH, int cropR, int cropB,
        int chromaFormatIdc, int profileIdc, int profileCompat,
        int matrixCoefficients, bool fullRange,
        Span<byte> hvcCDst, out int hvcCLen, out byte[] rentedPrimary)
    {
        int subW = chromaFormatIdc is 1 or 2 ? 2 : 1;
        int subH = chromaFormatIdc == 1 ? 2 : 1;
        int cw = alignedW / subW;
        int confCropR = cropR / subW;
        int confCropB = cropB / subH;

        Span<byte> vps = stackalloc byte[96];
        Span<byte> sps = stackalloc byte[160];
        Span<byte> pps = stackalloc byte[96];
        int vpsLen = BuildVpsInto(vps, profileIdc, profileCompat, 93, chromaFormatIdc);
        int spsLen = BuildSpsInto(
            sps, alignedW, alignedH, confCropR, confCropB, chromaFormatIdc, profileIdc, profileCompat, 93,
            log2MinCb: 3, log2DiffMaxMinCb: 1,
            pcmEnabled: true, log2MinPcm: 3, log2DiffMaxMinPcm: 0,
            saoEnabled: false, matrixCoefficients: matrixCoefficients, fullRange: fullRange);
        int ppsLen = BuildPpsInto(pps, initQp: 26, deblockingDisabled: true, signDataHiding: false);

        byte generalConstraint0 = profileIdc == 4 ? (byte)0x9E : (byte)0x90;
        hvcCLen = HevcCoreBitStream.BuildHvcCInto(
            hvcCDst, vps[..vpsLen], sps[..spsLen], pps[..ppsLen], profileIdc, profileCompat, 93,
            chromaFormatIdc, 8, 8,
            constraintBytesLo: profileIdc == 4 ? 0x38000000 : 0,
            generalConstraint0: generalConstraint0);

        HevcBitWriter hdr = t_bw ??= new HevcBitWriter();
        hdr.Reset();
        hdr.WriteBit(1);
        hdr.WriteBit(0);
        hdr.WriteUe(0);
        hdr.WriteUe(2);
        hdr.WriteSe(0);
        hdr.WriteRbspTrailingBits();
        Span<byte> headerBytes = stackalloc byte[16];
        int hdrLen = hdr.CopyToSpan(headerBytes);

        HevcCabacEncoder cabac = t_cabac ?? new HevcCabacEncoder();
        t_cabac = null;
        try
        {
            cabac.Reset();
            cabac.InitContexts(0, 26);

            int ctbsW = alignedW >> 4;
            int ctbsH = alignedH >> 4;
            int pcw = 8 / subW;
            int pch = 8 / subH;
            Span<byte> pcmBuf = stackalloc byte[(8 * 8) + (2 * pcw * pch)];

            for (int cy = 0; cy < ctbsH; cy++)
            {
                for (int cx = 0; cx < ctbsW; cx++)
                {
                    int xCtb = cx << 4;
                    int yCtb = cy << 4;

                    // split_cu_flag = 1 (16x16 -> four 8x8 CUs); ctxInc = (left deeper?) + (top deeper?)
                    int splitCtx = HevcCabacTables.CtxSplitCodingQuadtreeFlag + (cx > 0 ? 1 : 0) + (cy > 0 ? 1 : 0);
                    cabac.EncodeDecision(splitCtx, 1);

                    for (int q = 0; q < 4; q++)
                    {
                        int qx = xCtb + ((q & 1) << 3);
                        int qy = yCtb + ((q >> 1) << 3);

                        // part_mode = PART_2Nx2N (bin = 1 at minCbSize=8)
                        cabac.EncodeDecision(HevcCabacTables.CtxPartMode, 1);
                        // pcm_flag = 1 (terminate bin)
                        cabac.EncodeTerminate(1);

                        // Pack raw PCM samples (Y, Cb, Cr) with wide unaligned copies
                        int k = 0;
                        for (int y = 0; y < 8; y++)
                        {
                            ulong row8 = Unsafe.ReadUnaligned<ulong>(ref yPlane[((qy + y) * alignedW) + qx]);
                            Unsafe.WriteUnaligned(ref pcmBuf[k], row8);
                            k += 8;
                        }

                        int qcx = qx / subW;
                        int qcy = qy / subH;
                        if (pcw == 8)
                        {
                            for (int y = 0; y < pch; y++)
                            {
                                ulong row8 = Unsafe.ReadUnaligned<ulong>(ref cbPlane[((qcy + y) * cw) + qcx]);
                                Unsafe.WriteUnaligned(ref pcmBuf[k], row8);
                                k += 8;
                            }
                            for (int y = 0; y < pch; y++)
                            {
                                ulong row8 = Unsafe.ReadUnaligned<ulong>(ref crPlane[((qcy + y) * cw) + qcx]);
                                Unsafe.WriteUnaligned(ref pcmBuf[k], row8);
                                k += 8;
                            }
                        }
                        else
                        {
                            for (int y = 0; y < pch; y++)
                            {
                                uint row4 = Unsafe.ReadUnaligned<uint>(ref cbPlane[((qcy + y) * cw) + qcx]);
                                Unsafe.WriteUnaligned(ref pcmBuf[k], row4);
                                k += 4;
                            }
                            for (int y = 0; y < pch; y++)
                            {
                                uint row4 = Unsafe.ReadUnaligned<uint>(ref crPlane[((qcy + y) * cw) + qcx]);
                                Unsafe.WriteUnaligned(ref pcmBuf[k], row4);
                                k += 4;
                            }
                        }

                        cabac.WritePcmData(pcmBuf);
                    }

                    // end_of_slice_segment_flag
                    bool isLast = (cx == ctbsW - 1 && cy == ctbsH - 1);
                    cabac.EncodeTerminate(isLast ? 1 : 0);
                }
            }

            ReadOnlySpan<byte> cabacSpan = cabac.FinishSpan();
            return HevcCoreBitStream.WriteLengthPrefixedEscapedNal(
                HevcCoreBitStream.NalIdrWRadl, headerBytes[..hdrLen], cabacSpan, out rentedPrimary);
        }
        finally
        {
            t_cabac ??= cabac;
        }
    }

    private static int EncodeLossyIntraPooled(
        ReadOnlySpan<byte> rgba, int width, int height, int quality,
        Span<byte> hvcCDst, out int hvcCLen,
        out ushort cp, out ushort tc, out ushort mc, out bool fr,
        out byte[] rentedPrimary)
    {
        bool use444 = (width & 1) != 0 || (height & 1) != 0;
        int chromaFormatIdc = use444 ? 3 : 1;
        int subShift = use444 ? 0 : 1;
        int profileIdc = use444 ? 4 : 1;
        int profileCompat = use444 ? 0x08000000 : 0x60000000;
        int cSize = 8 >> subShift;

        int qp = Math.Clamp((int)MathF.Round((100 - quality) * 0.45f), 4, 46);
        int alignedW = Math.Max(16, (width + 15) & ~15);
        int alignedH = Math.Max(16, (height + 15) & ~15);
        int cropR = (alignedW - width) >> subShift;
        int cropB = (alignedH - height) >> subShift;
        int cw = alignedW >> subShift;
        int ch = alignedH >> subShift;

        int yLen = alignedW * alignedH;
        int cLen = cw * ch;
        ushort[] yPlane = ArrayPool<ushort>.Shared.Rent(yLen);
        ushort[] cbPlane = ArrayPool<ushort>.Shared.Rent(cLen);
        ushort[] crPlane = ArrayPool<ushort>.Shared.Rent(cLen);
        int gridW4 = alignedW >> 2;
        int gridLen = gridW4 * (alignedH >> 2);
        byte[] intraModes = ArrayPool<byte>.Shared.Rent(gridLen);

        try
        {
            if (use444)
                ConvertRgbaToYCbCr444(rgba, width, height, alignedW, alignedH, yPlane, cbPlane, crPlane);
            else
                ConvertRgbaToYCbCr420Fast(rgba, width, height, alignedW, alignedH, yPlane, cbPlane, crPlane);

            Span<byte> vps = stackalloc byte[96];
            Span<byte> sps = stackalloc byte[160];
            Span<byte> pps = stackalloc byte[96];
            int vpsLen = BuildVpsInto(vps, profileIdc, profileCompat, 93, chromaFormatIdc);
            int spsLen = BuildSpsInto(
                sps, alignedW, alignedH, cropR, cropB, chromaFormatIdc, profileIdc, profileCompat, levelIdc: 93,
                log2MinCb: 3, log2DiffMaxMinCb: 1,
                pcmEnabled: false, log2MinPcm: 3, log2DiffMaxMinPcm: 0,
                saoEnabled: false, matrixCoefficients: 6, fullRange: true);
            int ppsLen = BuildPpsInto(pps, initQp: qp, deblockingDisabled: true, signDataHiding: false);
            hvcCLen = HevcCoreBitStream.BuildHvcCInto(
                hvcCDst, vps[..vpsLen], sps[..spsLen], pps[..ppsLen], profileIdc, profileCompat, 93, chromaFormatIdc, 8, 8,
                constraintBytesLo: use444 ? 0x38000000 : 0,
                generalConstraint0: use444 ? (byte)0x9E : (byte)0x90);

            HevcBitWriter hdr = t_bw ??= new HevcBitWriter();
            hdr.Reset();
            hdr.WriteBit(1);
            hdr.WriteBit(0);
            hdr.WriteUe(0);
            hdr.WriteUe(2);
            hdr.WriteSe(0);
            hdr.WriteRbspTrailingBits();
            Span<byte> headerBytes = stackalloc byte[16];
            int hdrLen = hdr.CopyToSpan(headerBytes);

            HevcSps reconSps = t_reconSps ??= new HevcSps();
            reconSps.Width = alignedW;
            reconSps.Height = alignedH;
            reconSps.ChromaFormatIdc = chromaFormatIdc;
            reconSps.BitDepthLuma = 8;
            reconSps.BitDepthChroma = 8;
            reconSps.Log2MinCbSize = 3;
            reconSps.Log2CtbSize = 4;
            reconSps.Log2MinTbSize = 2;
            reconSps.Log2MaxTbSize = 4;
            reconSps.StrongIntraSmoothingEnabled = false;
            reconSps.IntraSmoothingDisabled = false;

            HevcPps reconPps = t_reconPps ??= new HevcPps();
            reconPps.ConstrainedIntraPred = false;
            reconPps.TilesEnabled = false;
            reconPps.EnsureTileTables(reconSps);

            using var reconFb = HevcFrameBuffer.RentForIntraEncode(reconSps);
            ushort[] reconY = reconFb.PlaneY;
            ushort[] reconCb = reconFb.PlaneCb;
            ushort[] reconCr = reconFb.PlaneCr;
            ushort[] predCbBuf = ArrayPool<ushort>.Shared.Rent(64);
            ushort[] predCrBuf = ArrayPool<ushort>.Shared.Rent(64);
            ushort[] bestPredBuf = ArrayPool<ushort>.Shared.Rent(64);
            ushort[] trialPredBuf = ArrayPool<ushort>.Shared.Rent(64);
            Span<int> dqScratch = stackalloc int[64];
            Span<int> resScratch = stackalloc int[64];
            HevcSps reconMiniSps = t_reconMiniSps ??= new HevcSps();
            reconMiniSps.ChromaFormatIdc = chromaFormatIdc;
            reconMiniSps.BitDepthLuma = 8;
            reconMiniSps.BitDepthChroma = 8;
            reconMiniSps.ScalingListEnabled = false;
            HevcPps reconMiniPps = t_reconMiniPps ??= new HevcPps();

            intraModes.AsSpan(0, gridLen).Fill((byte)1);

            HevcCabacEncoder cabac = t_cabac ?? new HevcCabacEncoder();
            t_cabac = null;
            cabac.Reset();
            cabac.InitContexts(0, qp);

            int ctbsW = alignedW >> 4;
            int ctbsH = alignedH >> 4;
            int[] qY = ArrayPool<int>.Shared.Rent(64);
            int[] qCb = ArrayPool<int>.Shared.Rent(64);
            int[] qCr = ArrayPool<int>.Shared.Rent(64);
            int qpC = HevcTransformAndQuant.DeriveChromaQp(qp, 0, 0, 0, chromaFormatIdc, 0);
            try {

            for (int cy = 0; cy < ctbsH; cy++)
            {
                for (int cx = 0; cx < ctbsW; cx++)
                {
                    int xCtb = cx << 4;
                    int yCtb = cy << 4;

                    // Always split 16x16 CTU into four 8x8 CUs; ctxInc = (left deeper?) + (top deeper?)
                    int splitCtx = HevcCabacTables.CtxSplitCodingQuadtreeFlag + (cx > 0 ? 1 : 0) + (cy > 0 ? 1 : 0);
                    cabac.EncodeDecision(splitCtx, 1);

                    for (int q = 0; q < 4; q++)
                    {
                        int x0 = xCtb + ((q & 1) << 3);
                        int y0 = yCtb + ((q >> 1) << 3);
                        int cx0 = x0 >> subShift;
                        int cy0 = y0 >> subShift;

                        // part_mode = PART_2Nx2N
                        cabac.EncodeDecision(HevcCabacTables.CtxPartMode, 1);

                        // Pick best luma mode among DC(1), Vertical(26), Horizontal(10), Planar(0) using exact §8.4.4.2 predictor
                        int bestMode = ChooseBestIntraMode(reconFb, reconPps, yPlane, alignedW, x0, y0, ref bestPredBuf, ref trialPredBuf);
                        EncodeLumaIntraMode(cabac, intraModes, gridW4, x0, y0, yCtb, bestMode);

                        // Stamp 8x8 luma mode into 4x4 grid
                        for (int dy = 0; dy < 2; dy++)
                        {
                            for (int dx = 0; dx < 2; dx++)
                            {
                                int gIdx = (((y0 >> 2) + dy) * gridW4) + (x0 >> 2) + dx;
                                intraModes[gIdx] = (byte)bestMode;
                                reconFb.PredMode[gIdx] = (byte)HevcPredMode.Intra;
                                reconFb.IntraPredModeY[gIdx] = (byte)bestMode;
                                reconFb.SliceAddrRs[gIdx] = 0;
                            }
                        }

                        // Chroma intra mode = DM (0 bit) -> reuses bestMode
                        cabac.EncodeDecision(HevcCabacTables.CtxIntraChromaPredMode, 0);

                        // Transform + Quant for 8x8 luma, 4x4 Cb, 4x4 Cr
                        bool cbfY = ForwardTransformQuant(yPlane, alignedW, x0, y0, bestPredBuf, 8, qp, false, qY);

                        HevcIntraPrediction.Predict(reconFb, reconPps, 1, cx0, cy0, cSize, bestMode, predCbBuf, cSize);
                        HevcIntraPrediction.Predict(reconFb, reconPps, 2, cx0, cy0, cSize, bestMode, predCrBuf, cSize);
                        bool cbfCb = ForwardTransformQuant(cbPlane, cw, cx0, cy0, predCbBuf, cSize, qpC, true, qCb);
                        bool cbfCr = ForwardTransformQuant(crPlane, cw, cx0, cy0, predCrBuf, cSize, qpC, true, qCr);

                        cabac.EncodeDecision(HevcCabacTables.CtxCbfCbCr, cbfCb ? 1 : 0);
                        cabac.EncodeDecision(HevcCabacTables.CtxCbfCbCr, cbfCr ? 1 : 0);
                        cabac.EncodeDecision(HevcCabacTables.CtxCbfLuma + 1, cbfY ? 1 : 0);

                        if (cbfY)
                        {
                            HevcResidualDecoder.EncodeResidualCoding(cabac, qY, 8, 0, true, bestMode, chromaFormatIdc);
                            ReconstructBlock(qY, 8, 0, qp, bestPredBuf, reconY, alignedW, x0, y0, dqScratch, resScratch, reconMiniSps, reconMiniPps);
                        }
                        else
                        {
                            WriteBlock(bestPredBuf, 8, reconY, alignedW, x0, y0);
                        }

                        if (cbfCb)
                        {
                            HevcResidualDecoder.EncodeResidualCoding(cabac, qCb, cSize, 1, true, bestMode, chromaFormatIdc);
                            ReconstructBlock(qCb, cSize, 1, qpC, predCbBuf, reconCb, cw, cx0, cy0, dqScratch, resScratch, reconMiniSps, reconMiniPps);
                        }
                        else
                        {
                            WriteBlock(predCbBuf, cSize, reconCb, cw, cx0, cy0);
                        }

                        if (cbfCr)
                        {
                            HevcResidualDecoder.EncodeResidualCoding(cabac, qCr, cSize, 2, true, bestMode, chromaFormatIdc);
                            ReconstructBlock(qCr, cSize, 2, qpC, predCrBuf, reconCr, cw, cx0, cy0, dqScratch, resScratch, reconMiniSps, reconMiniPps);
                        }
                        else
                        {
                            WriteBlock(predCrBuf, cSize, reconCr, cw, cx0, cy0);
                        }
                    }

                    bool isLast = (cx == ctbsW - 1 && cy == ctbsH - 1);
                    cabac.EncodeTerminate(isLast ? 1 : 0);
                }
            }

            cp = 1;
            tc = 13;
            mc = 6;
            fr = true;
            ReadOnlySpan<byte> cabacSpan = cabac.FinishSpan();
            return HevcCoreBitStream.WriteLengthPrefixedEscapedNal(
                HevcCoreBitStream.NalIdrWRadl, headerBytes[..hdrLen], cabacSpan, out rentedPrimary);
            }
            finally
            {
                t_cabac ??= cabac;
                ArrayPool<int>.Shared.Return(qCr);
                ArrayPool<int>.Shared.Return(qCb);
                ArrayPool<int>.Shared.Return(qY);
                ArrayPool<ushort>.Shared.Return(trialPredBuf);
                ArrayPool<ushort>.Shared.Return(bestPredBuf);
                ArrayPool<ushort>.Shared.Return(predCrBuf);
                ArrayPool<ushort>.Shared.Return(predCbBuf);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(intraModes);
            ArrayPool<ushort>.Shared.Return(crPlane);
            ArrayPool<ushort>.Shared.Return(cbPlane);
            ArrayPool<ushort>.Shared.Return(yPlane);
        }
    }

    private static int ChooseBestIntraMode(
        HevcFrameBuffer reconFb, HevcPps reconPps, ushort[] orig, int w, int x0, int y0,
        ref ushort[] bestPred, ref ushort[] trialPred)
    {
        // Fetch reference samples ONCE per 8x8 CU: DC(1), V(26), H(10) do not filter refs at nTbS=8
        // (IntraHorVerDistThres[3]=7); then filter once and evaluate Planar(0).
        Span<int> pTop = stackalloc int[17];
        Span<int> pLeft = stackalloc int[17];
        HevcIntraPrediction.BuildRefSamplesForIntra(reconFb, reconPps, 0, x0, y0, 8, pTop, pLeft);

        ReadOnlySpan<int> unfiltered = [1, 26, 10];
        int bestMode = 1;
        int bestSad = int.MaxValue;

        for (int i = 0; i < unfiltered.Length; i++)
        {
            int mode = unfiltered[i];
            HevcIntraPrediction.PredictFromRefSamples(reconFb, 0, 8, mode, pTop, pLeft, trialPred, 8);
            int sad = ComputeSad8x8Fast(orig, w, x0, y0, trialPred);
            if (sad < bestSad)
            {
                bestSad = sad;
                bestMode = mode;
                (bestPred, trialPred) = (trialPred, bestPred);
            }
        }

        HevcIntraPrediction.ApplyRefFilterForIntra(reconFb, 0, 8, pTop, pLeft);
        HevcIntraPrediction.PredictFromRefSamples(reconFb, 0, 8, 0, pTop, pLeft, trialPred, 8);
        int planarSad = ComputeSad8x8Fast(orig, w, x0, y0, trialPred);
        if (planarSad < bestSad)
        {
            bestMode = 0;
            (bestPred, trialPred) = (trialPred, bestPred);
        }
        return bestMode;
    }

    private static void EncodeLumaIntraMode(
        HevcCabacEncoder cabac, byte[] intraModes, int gridW4, int x0, int y0, int yCtb, int mode)
    {
        int candA = x0 > 0 ? intraModes[((y0 >> 2) * gridW4) + ((x0 - 1) >> 2)] : 1;
        int candB = y0 > yCtb && y0 > 0 ? intraModes[(((y0 - 1) >> 2) * gridW4) + (x0 >> 2)] : 1;
        Span<int> mpm = stackalloc int[3];
        if (candA == candB)
        {
            if (candA < 2) { mpm[0] = 0; mpm[1] = 1; mpm[2] = 26; }
            else { mpm[0] = candA; mpm[1] = 2 + ((candA + 29) % 32); mpm[2] = 2 + ((candA - 1) % 32); }
        }
        else
        {
            mpm[0] = candA; mpm[1] = candB;
            mpm[2] = (candA != 0 && candB != 0) ? 0 : ((candA != 1 && candB != 1) ? 1 : 26);
        }

        int mpmIdx = -1;
        for (int i = 0; i < 3; i++)
            if (mpm[i] == mode) { mpmIdx = i; break; }

        if (mpmIdx >= 0)
        {
            cabac.EncodeDecision(HevcCabacTables.CtxPrevIntraLumaPredFlag, 1);
            if (mpmIdx == 0) cabac.EncodeBypass(0);
            else { cabac.EncodeBypass(1); cabac.EncodeBypass(mpmIdx - 1); }
        }
        else
        {
            cabac.EncodeDecision(HevcCabacTables.CtxPrevIntraLumaPredFlag, 0);
            if (mpm[0] > mpm[1]) (mpm[0], mpm[1]) = (mpm[1], mpm[0]);
            if (mpm[0] > mpm[2]) (mpm[0], mpm[2]) = (mpm[2], mpm[0]);
            if (mpm[1] > mpm[2]) (mpm[1], mpm[2]) = (mpm[2], mpm[1]);
            int rem = mode;
            if (rem > mpm[2]) rem--;
            if (rem > mpm[1]) rem--;
            if (rem > mpm[0]) rem--;
            cabac.EncodeBypassBits(rem, 5);
        }
    }

    private static bool ForwardTransformQuant(
        ushort[] orig, int stride, int x0, int y0, ushort[] pred, int size, int qp, bool isChroma, int[] qOut)
    {
        int n = size * size;
        Span<int> res = stackalloc int[n];
        Span<int> tr = stackalloc int[n];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                res[(y * size) + x] = orig[((y0 + y) * stride) + x0 + x] - pred[(y * size) + x];

        if (size == 4 && !isChroma)
            HevcTransformAndQuant.ForwardDst4x4(res, tr, 8);
        else
            HevcTransformAndQuant.ForwardDct2D(res, tr, size, 8);

        int log2S = System.Numerics.BitOperations.TrailingZeroCount((uint)size);
        int qBits = 14 + (qp / 6) + (15 - 8 - log2S);
        int qScale = HevcTransformAndQuant.ForwardQuantScale[qp % 6];
        int add = 1 << (qBits - 1); // Intra deadzone rounding ~1/2

        return QuantizeBlockFast(tr, qOut, n, qScale, qBits, add);
    }

    private static void ReconstructBlock(
        int[] qCoeffs, int size, int cIdx, int qp, ushort[] pred, ushort[] recon, int stride, int x0, int y0,
        Span<int> dqScratch, Span<int> resScratch, HevcSps miniSps, HevcPps miniPps)
    {
        int n = size * size;
        Span<int> dq = dqScratch[..n];
        Span<int> res = resScratch[..n];
        dq.Clear();
        HevcTransformAndQuant.Dequantize(miniSps, miniPps, qCoeffs.AsSpan(0, n), dq, size, cIdx, true, qp, 8);
        HevcTransformAndQuant.InverseDct2D(dq, res, size, 8);
        for (int y = 0; y < size; y++)
        {
            int dstRow = ((y0 + y) * stride) + x0;
            int srcRow = y * size;
            for (int x = 0; x < size; x++)
                recon[dstRow + x] = (ushort)Math.Clamp(pred[srcRow + x] + res[srcRow + x], 0, 255);
        }
    }

    private static void WriteBlock(ushort[] pred, int size, ushort[] recon, int stride, int x0, int y0)
    {
        for (int y = 0; y < size; y++)
            pred.AsSpan(y * size, size).CopyTo(recon.AsSpan(((y0 + y) * stride) + x0, size));
    }

    private static int BuildVpsInto(Span<byte> dst, int profileIdc, int profileCompat, int levelIdc, int chromaFormatIdc)
    {
        HevcBitWriter bw = t_bw ??= new HevcBitWriter();
        bw.Reset();
        bw.WriteBits(0, 4);
        bw.WriteBits(3, 2);
        bw.WriteBits(0, 6);
        bw.WriteBits(0, 3);
        bw.WriteBit(1);
        bw.WriteBits(0xFFFF, 16);
        WriteProfileTierLevel(bw, profileIdc, profileCompat, levelIdc, chromaFormatIdc);
        bw.WriteBit(0);
        bw.WriteUe(0);
        bw.WriteUe(0);
        bw.WriteUe(0);
        bw.WriteBits(0, 6);
        bw.WriteUe(0);
        bw.WriteBit(0);
        bw.WriteBit(0);
        bw.WriteRbspTrailingBits();
        Span<byte> rbsp = stackalloc byte[96];
        int len = bw.CopyToSpan(rbsp);
        return HevcCoreBitStream.WrapNalInto(HevcCoreBitStream.NalVps, rbsp[..len], dst);
    }

    private static int BuildSpsInto(
        Span<byte> dst, int width, int height, int cropRight, int cropBottom, int chromaFormatIdc,
        int profileIdc, int profileCompat, int levelIdc,
        int log2MinCb, int log2DiffMaxMinCb,
        bool pcmEnabled, int log2MinPcm, int log2DiffMaxMinPcm,
        bool saoEnabled, int matrixCoefficients, bool fullRange)
    {
        HevcBitWriter bw = t_bw ??= new HevcBitWriter();
        bw.Reset();
        bw.WriteBits(0, 4); // sps_video_parameter_set_id
        bw.WriteBits(0, 3); // sps_max_sub_layers_minus1
        bw.WriteBit(1);     // sps_temporal_id_nesting_flag
        WriteProfileTierLevel(bw, profileIdc, profileCompat, levelIdc, chromaFormatIdc);
        bw.WriteUe(0); // sps_seq_parameter_set_id
        bw.WriteUe(chromaFormatIdc);
        if (chromaFormatIdc == 3)
            bw.WriteBit(0); // separate_colour_plane_flag
        bw.WriteUe(width);
        bw.WriteUe(height);
        if (cropRight > 0 || cropBottom > 0)
        {
            bw.WriteBit(1);
            bw.WriteUe(0);
            bw.WriteUe(cropRight);
            bw.WriteUe(0);
            bw.WriteUe(cropBottom);
        }
        else
        {
            bw.WriteBit(0);
        }
        bw.WriteUe(0); // bit_depth_luma_minus8
        bw.WriteUe(0); // bit_depth_chroma_minus8
        bw.WriteUe(0); // log2_max_pic_order_cnt_lsb_minus4
        bw.WriteBit(0); // sps_sub_layer_ordering_info_present_flag
        bw.WriteUe(0); // sps_max_dec_pic_buffering_minus1
        bw.WriteUe(0); // sps_max_num_reorder_pics
        bw.WriteUe(0); // sps_max_latency_increase_plus1
        bw.WriteUe(log2MinCb - 3);
        bw.WriteUe(log2DiffMaxMinCb);
        bw.WriteUe(0); // log2_min_luma_transform_block_size_minus2 (4x4)
        bw.WriteUe(Math.Min(3, (log2MinCb + log2DiffMaxMinCb) - 2)); // max TB <= min(32, CTB)
        bw.WriteUe(0); // max_transform_hierarchy_depth_inter
        bw.WriteUe(0); // max_transform_hierarchy_depth_intra
        bw.WriteBit(0); // scaling_list_enabled_flag
        bw.WriteBit(0); // amp_enabled_flag
        bw.WriteBit(saoEnabled ? 1 : 0);
        bw.WriteBit(pcmEnabled ? 1 : 0);
        if (pcmEnabled)
        {
            bw.WriteBits(7, 4); // pcm_sample_bit_depth_luma_minus1
            bw.WriteBits(7, 4); // pcm_sample_bit_depth_chroma_minus1
            bw.WriteUe(log2MinPcm - 3);
            bw.WriteUe(log2DiffMaxMinPcm);
            bw.WriteBit(1); // pcm_loop_filter_disabled_flag
        }
        bw.WriteUe(0); // num_short_term_ref_pic_sets
        bw.WriteBit(0); // long_term_ref_pics_present_flag
        bw.WriteBit(0); // sps_temporal_mvp_enabled_flag
        bw.WriteBit(0); // strong_intra_smoothing_enabled_flag

        // VUI parameters
        bw.WriteBit(1); // vui_parameters_present_flag
        bw.WriteBit(0); // aspect_ratio_info_present_flag
        bw.WriteBit(0); // overscan_info_present_flag
        bw.WriteBit(1); // video_signal_type_present_flag
        bw.WriteBits(5, 3); // video_format = unspecified
        bw.WriteBit(fullRange ? 1 : 0);
        bw.WriteBit(1); // colour_description_present_flag
        bw.WriteBits(1, 8);  // colour_primaries = BT.709
        bw.WriteBits(13, 8); // transfer_characteristics = sRGB
        bw.WriteBits(matrixCoefficients, 8);
        bw.WriteBit(0); // chroma_loc_info_present_flag
        bw.WriteBit(0); // neutral_chroma_indication_flag
        bw.WriteBit(0); // field_seq_flag
        bw.WriteBit(0); // frame_field_info_present_flag
        bw.WriteBit(0); // default_display_window_flag
        bw.WriteBit(0); // vui_timing_info_present_flag
        bw.WriteBit(0); // bitstream_restriction_flag

        bw.WriteBit(0);
        bw.WriteRbspTrailingBits();
        Span<byte> rbsp = stackalloc byte[144];
        int len = bw.CopyToSpan(rbsp);
        return HevcCoreBitStream.WrapNalInto(HevcCoreBitStream.NalSps, rbsp[..len], dst);
    }

    private static int BuildPpsInto(Span<byte> dst, int initQp, bool deblockingDisabled, bool signDataHiding)
    {
        HevcBitWriter bw = t_bw ??= new HevcBitWriter();
        bw.Reset();
        bw.WriteUe(0);
        bw.WriteUe(0);
        bw.WriteBit(0);
        bw.WriteBit(0);
        bw.WriteBits(0, 3);
        bw.WriteBit(signDataHiding ? 1 : 0);
        bw.WriteBit(0);
        bw.WriteUe(0);
        bw.WriteUe(0);
        bw.WriteSe(initQp - 26);
        bw.WriteBit(0);
        bw.WriteBit(0);
        bw.WriteBit(0);
        bw.WriteSe(0);
        bw.WriteSe(0);
        bw.WriteBit(0);
        bw.WriteBit(0);
        bw.WriteBit(0);
        bw.WriteBit(0);
        bw.WriteBit(0);
        bw.WriteBit(0);
        bw.WriteBit(1);
        bw.WriteBit(1);
        bw.WriteBit(0);
        bw.WriteBit(deblockingDisabled ? 1 : 0);
        if (!deblockingDisabled) { bw.WriteSe(0); bw.WriteSe(0); }
        bw.WriteBit(0);
        bw.WriteBit(0);
        bw.WriteUe(0);
        bw.WriteBit(0);
        bw.WriteBit(0);
        bw.WriteRbspTrailingBits();
        Span<byte> rbsp = stackalloc byte[64];
        int len = bw.CopyToSpan(rbsp);
        return HevcCoreBitStream.WrapNalInto(HevcCoreBitStream.NalPps, rbsp[..len], dst);
    }

    private static void WriteProfileTierLevel(HevcBitWriter bw, int profileIdc, int profileCompat, int levelIdc, int chromaFormatIdc)
    {
        bw.WriteBits(0, 2); // general_profile_space
        bw.WriteBit(0);     // general_tier_flag
        bw.WriteBits(profileIdc, 5);
        bw.WriteBits((uint)profileCompat, 32);
        bw.WriteBit(1); // general_progressive_source_flag
        bw.WriteBit(0); // general_interlaced_source_flag
        bw.WriteBit(0); // general_non_packed_constraint_flag
        bw.WriteBit(1); // general_frame_only_constraint_flag
        if (profileIdc == 4)
        {
            // RExt constraint flags: max_12bit, max_10bit, max_8bit, max_422, max_420, max_mono, intra, one_pic, lower_bit_rate
            bw.WriteBit(1); // max_12bit
            bw.WriteBit(1); // max_10bit
            bw.WriteBit(1); // max_8bit
            bw.WriteBit(chromaFormatIdc <= 2 ? 1 : 0); // max_422
            bw.WriteBit(chromaFormatIdc <= 1 ? 1 : 0); // max_420
            bw.WriteBit(chromaFormatIdc == 0 ? 1 : 0); // max_mono
            bw.WriteBit(1); // intra_constraint
            bw.WriteBit(1); // one_picture_only
            bw.WriteBit(1); // lower_bit_rate
            bw.WriteBits(0, 35);
        }
        else
        {
            bw.WriteBits(0, 44);
        }
        bw.WriteBits(levelIdc, 8);
    }

    private static void ConvertRgbaToYCbCr444(
        ReadOnlySpan<byte> rgba, int width, int height, int alignedW, int alignedH,
        ushort[] yPlane, ushort[] cbPlane, ushort[] crPlane)
    {
        for (int y = 0; y < alignedH; y++)
        {
            int sy = Math.Min(y, height - 1);
            int srcRow = sy * width * 4;
            int dstRow = y * alignedW;
            for (int x = 0; x < alignedW; x++)
            {
                int sx = Math.Min(x, width - 1);
                int si = srcRow + (sx * 4);
                int r = rgba[si], g = rgba[si + 1], b = rgba[si + 2];
                yPlane[dstRow + x] = (ushort)Math.Clamp(((77 * r) + (150 * g) + (29 * b) + 128) >> 8, 0, 255);
                cbPlane[dstRow + x] = (ushort)Math.Clamp((((-43 * r) - (85 * g) + (128 * b) + 128) >> 8) + 128, 0, 255);
                crPlane[dstRow + x] = (ushort)Math.Clamp((((128 * r) - (107 * g) - (21 * b) + 128) >> 8) + 128, 0, 255);
            }
        }
    }
}
