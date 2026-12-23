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
    public sealed record EncodedMeta(
        byte[] HvcC,
        byte[] PrimaryBitStream,
        ushort ColorPrimaries,
        ushort TransferCharacteristics,
        ushort MatrixCoefficients,
        bool FullRange);

    public static EncodedMeta EncodeRgba(ReadOnlySpan<byte> rgba, int width, int height, int quality)
    {
        // HEVC 4:2:0 conformance crop window uses SubWidthC=2, SubHeightC=2 so odd dimensions require 4:4:4.
        if (quality >= 100 || (width & 1) != 0 || (height & 1) != 0)
            return EncodeLosslessIpcM(rgba, width, height);
        return EncodeLossyIntra420(rgba, width, height, quality);
    }

    public static EncodedMeta EncodeAlphaMonochrome(ReadOnlySpan<byte> rgba, int width, int height)
    {
        int alignedW = Math.Max(16, (width + 15) & ~15);
        int alignedH = Math.Max(16, (height + 15) & ~15);
        int cropR = alignedW - width;
        int cropB = alignedH - height;

        byte[] yPlane = new byte[alignedW * alignedH];
        for (int y = 0; y < alignedH; y++)
        {
            int sy = Math.Min(y, height - 1);
            for (int x = 0; x < alignedW; x++)
            {
                int sx = Math.Min(x, width - 1);
                yPlane[(y * alignedW) + x] = rgba[(((sy * width) + sx) * 4) + 3];
            }
        }

        // Encode 8-bit alpha (neutral Cb/Cr = 128) using standard I_PCM; use 4:4:4 when width/height is odd
        // so the SPS conformance crop window preserves exact odd dimensions.
        bool isOdd = (width & 1) != 0 || (height & 1) != 0;
        int chromaFormatIdc = isOdd ? 3 : 1;
        int sub = isOdd ? 1 : 2;
        byte[] cbPlane = new byte[(alignedW / sub) * (alignedH / sub)];
        byte[] crPlane = new byte[(alignedW / sub) * (alignedH / sub)];
        Array.Fill(cbPlane, (byte)128);
        Array.Fill(crPlane, (byte)128);

        return EncodeIpcMContainer(
            yPlane, cbPlane, crPlane, alignedW, alignedH, cropR, cropB,
            chromaFormatIdc: chromaFormatIdc,
            profileIdc: isOdd ? 4 : 1,
            profileCompat: isOdd ? 0x08000000 : 0x60000000,
            matrixCoefficients: 6, fullRange: true);
    }

    private static EncodedMeta EncodeLosslessIpcM(ReadOnlySpan<byte> rgba, int width, int height)
    {
        // Pad to multiple of 16 (CTU size = 16, CU size = 8, aligned cleanly for conformance window)
        int alignedW = Math.Max(16, (width + 15) & ~15);
        int alignedH = Math.Max(16, (height + 15) & ~15);
        int cropR = alignedW - width;
        int cropB = alignedH - height;

        // Identity GBR (matrix_coefficients = 0): Y = G, Cb = B, Cr = R
        int planeLen = alignedW * alignedH;
        byte[] gPlane = ArrayPool<byte>.Shared.Rent(planeLen);
        byte[] bPlane = ArrayPool<byte>.Shared.Rent(planeLen);
        byte[] rPlane = ArrayPool<byte>.Shared.Rent(planeLen);
        try
        {
            ConvertRgbaToGbr444Fast(rgba, width, height, alignedW, alignedH, gPlane, bPlane, rPlane);

            // Format Range Extensions (profile_idc = 4), 4:4:4 (chroma_format_idc = 3), Identity GBR
            return EncodeIpcMContainer(
                gPlane, bPlane, rPlane, alignedW, alignedH, cropR, cropB,
                chromaFormatIdc: 3, profileIdc: 4, profileCompat: 0x08000000,
                matrixCoefficients: 0, fullRange: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rPlane);
            ArrayPool<byte>.Shared.Return(bPlane);
            ArrayPool<byte>.Shared.Return(gPlane);
        }
    }

    private static EncodedMeta EncodeIpcMContainer(
        byte[] yPlane,
        byte[] cbPlane,
        byte[] crPlane,
        int alignedW,
        int alignedH,
        int cropR,
        int cropB,
        int chromaFormatIdc,
        int profileIdc,
        int profileCompat,
        int matrixCoefficients,
        bool fullRange)
    {
        int subW = chromaFormatIdc is 1 or 2 ? 2 : 1;
        int subH = chromaFormatIdc == 1 ? 2 : 1;
        int cw = alignedW / subW;
        int ch = alignedH / subH;
        // Conformance window offsets in units of SubWidthC / SubHeightC
        int confCropR = cropR / subW;
        int confCropB = cropB / subH;

        byte[] vps = BuildVps(profileIdc, profileCompat, 93, chromaFormatIdc);
        byte[] sps = BuildSps(
            alignedW, alignedH, confCropR, confCropB, chromaFormatIdc, profileIdc, profileCompat, 93,
            log2MinCb: 3, log2DiffMaxMinCb: 1, // MinCb=8, Ctb=16
            pcmEnabled: true, log2MinPcm: 3, log2DiffMaxMinPcm: 0, // PCM 8x8
            saoEnabled: false,
            matrixCoefficients: matrixCoefficients, fullRange: fullRange);
        byte[] pps = BuildPps(initQp: 26, deblockingDisabled: true, signDataHiding: false);

        byte generalConstraint0 = profileIdc == 4 ? (byte)0x9E : (byte)0x90;
        byte[] hvcC = HevcCoreBitStream.BuildHvcC(
            vps, sps, pps, profileIdc, profileCompat, 93,
            chromaFormatIdc, 8, 8,
            constraintBytesLo: profileIdc == 4 ? 0x38000000 : 0,
            generalConstraint0: generalConstraint0);

        // Build slice segment header (IDR_W_RADL, I-slice, QP 26)
        var hdr = new HevcBitWriter();
        hdr.WriteBit(1); // first_slice_segment_in_pic_flag
        hdr.WriteBit(0); // no_output_of_prior_pics_flag
        hdr.WriteUe(0);  // slice_pic_parameter_set_id
        hdr.WriteUe(2);  // slice_type = I
        hdr.WriteSe(0);  // slice_qp_delta
        hdr.WriteRbspTrailingBits(); // byte_alignment()
        byte[] headerBytes = hdr.ToArray();

        // Build CABAC slice data: every 16x16 CTU splits into 4x 8x8 CUs, each coded as I_PCM.
        var cabac = new HevcCabacEncoder();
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

        byte[] cabacBytes = cabac.Finish();
        byte[] rbsp = new byte[headerBytes.Length + cabacBytes.Length];
        headerBytes.CopyTo(rbsp, 0);
        cabacBytes.CopyTo(rbsp, headerBytes.Length);

        byte[] idrNal = HevcCoreBitStream.WrapNal(HevcCoreBitStream.NalIdrWRadl, rbsp);
        byte[] primary = HevcCoreBitStream.ToLengthPrefixed(idrNal);

        return new EncodedMeta(hvcC, primary, 1, 13, (ushort)matrixCoefficients, fullRange);
    }

    private static EncodedMeta EncodeLossyIntra420(ReadOnlySpan<byte> rgba, int width, int height, int quality)
    {
        int qp = Math.Clamp((int)MathF.Round((100 - quality) * 0.45f), 4, 46);
        int alignedW = Math.Max(16, (width + 15) & ~15);
        int alignedH = Math.Max(16, (height + 15) & ~15);
        int cropR = (alignedW - width) / 2;
        int cropB = (alignedH - height) / 2;
        int cw = alignedW / 2;
        int ch = alignedH / 2;

        // Convert RGBA -> full-range BT.601 YCbCr (padded) using pooled integer fixed-point planes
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
            ConvertRgbaToYCbCr420Fast(rgba, width, height, alignedW, alignedH, yPlane, cbPlane, crPlane);

            // Main profile 4:2:0, 8-bit, MinCb=8, Ctb=16, MinTb=4, MaxTb=32
            byte[] vps = BuildVps(1, 0x60000000, 93, 1);
            byte[] sps = BuildSps(
                alignedW, alignedH, cropR, cropB, chromaFormatIdc: 1, profileIdc: 1, profileCompat: 0x60000000, levelIdc: 93,
                log2MinCb: 3, log2DiffMaxMinCb: 1,
                pcmEnabled: false, log2MinPcm: 3, log2DiffMaxMinPcm: 0,
                saoEnabled: false,
                matrixCoefficients: 6, fullRange: true);
            byte[] pps = BuildPps(initQp: qp, deblockingDisabled: true, signDataHiding: false);
            byte[] hvcC = HevcCoreBitStream.BuildHvcC(vps, sps, pps, 1, 0x60000000, 93, 1, 8, 8);

            var hdr = new HevcBitWriter();
            hdr.WriteBit(1); // first_slice_segment_in_pic_flag
            hdr.WriteBit(0); // no_output_of_prior_pics_flag
            hdr.WriteUe(0);  // slice_pic_parameter_set_id
            hdr.WriteUe(2);  // slice_type = I
            hdr.WriteSe(0);  // slice_qp_delta
            hdr.WriteRbspTrailingBits();
            byte[] headerBytes = hdr.ToArray();

            // Reconstruction buffers (so encoder predictions match H.265 §8.4.4.2 decoder byte-for-byte!)
            var reconSps = new HevcSps
            {
                Width = alignedW,
                Height = alignedH,
                ChromaFormatIdc = 1,
                BitDepthLuma = 8,
                BitDepthChroma = 8,
                Log2MinCbSize = 3,
                Log2CtbSize = 4,
                Log2MinTbSize = 2,
                Log2MaxTbSize = 4,
                StrongIntraSmoothingEnabled = false,
                IntraSmoothingDisabled = false
            };
            var reconPps = new HevcPps { ConstrainedIntraPred = false, TilesEnabled = false };
            reconPps.EnsureTileTables(reconSps);
            using var reconFb = HevcFrameBuffer.RentForIntraEncode(reconSps);
            ushort[] reconY = reconFb.PlaneY;
            ushort[] reconCb = reconFb.PlaneCb;
            ushort[] reconCr = reconFb.PlaneCr;
            ushort[] predCbBuf = ArrayPool<ushort>.Shared.Rent(16);
            ushort[] predCrBuf = ArrayPool<ushort>.Shared.Rent(16);
            ushort[] bestPredBuf = ArrayPool<ushort>.Shared.Rent(64);
            ushort[] trialPredBuf = ArrayPool<ushort>.Shared.Rent(64);
            Span<int> dqScratch = stackalloc int[64];
            Span<int> resScratch = stackalloc int[64];
            var reconMiniSps = new HevcSps { BitDepthLuma = 8, BitDepthChroma = 8, ScalingListEnabled = false };
            var reconMiniPps = new HevcPps();

            intraModes.AsSpan(0, gridLen).Fill((byte)1);

            var cabac = new HevcCabacEncoder();
            cabac.InitContexts(0, qp);

            int ctbsW = alignedW >> 4;
            int ctbsH = alignedH >> 4;
            int[] qY = ArrayPool<int>.Shared.Rent(64);
            int[] qCb = ArrayPool<int>.Shared.Rent(16);
            int[] qCr = ArrayPool<int>.Shared.Rent(16);
            int qpC = HevcTransformAndQuant.DeriveChromaQp(qp, 0, 0, 0, 1, 0);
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
                        int cx0 = x0 >> 1;
                        int cy0 = y0 >> 1;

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

                        HevcIntraPrediction.Predict(reconFb, reconPps, 1, cx0, cy0, 4, bestMode, predCbBuf, 4);
                        HevcIntraPrediction.Predict(reconFb, reconPps, 2, cx0, cy0, 4, bestMode, predCrBuf, 4);
                        bool cbfCb = ForwardTransformQuant(cbPlane, cw, cx0, cy0, predCbBuf, 4, qpC, true, qCb);
                        bool cbfCr = ForwardTransformQuant(crPlane, cw, cx0, cy0, predCrBuf, 4, qpC, true, qCr);

                        // transform_tree syntax: log2TrafoSize = 3 (8x8), trafoDepth = 0
                        cabac.EncodeDecision(HevcCabacTables.CtxCbfCbCr, cbfCb ? 1 : 0);
                        cabac.EncodeDecision(HevcCabacTables.CtxCbfCbCr, cbfCr ? 1 : 0);
                        cabac.EncodeDecision(HevcCabacTables.CtxCbfLuma + 1, cbfY ? 1 : 0);

                        if (cbfY)
                        {
                            HevcResidualDecoder.EncodeResidualCoding(cabac, qY, 8, 0, true, bestMode, 1);
                            ReconstructBlock(qY, 8, 0, qp, bestPredBuf, reconY, alignedW, x0, y0, dqScratch, resScratch, reconMiniSps, reconMiniPps);
                        }
                        else
                        {
                            WriteBlock(bestPredBuf, 8, reconY, alignedW, x0, y0);
                        }

                        if (cbfCb)
                        {
                            HevcResidualDecoder.EncodeResidualCoding(cabac, qCb, 4, 1, true, bestMode, 1);
                            ReconstructBlock(qCb, 4, 1, qpC, predCbBuf, reconCb, cw, cx0, cy0, dqScratch, resScratch, reconMiniSps, reconMiniPps);
                        }
                        else
                        {
                            WriteBlock(predCbBuf, 4, reconCb, cw, cx0, cy0);
                        }

                        if (cbfCr)
                        {
                            HevcResidualDecoder.EncodeResidualCoding(cabac, qCr, 4, 2, true, bestMode, 1);
                            ReconstructBlock(qCr, 4, 2, qpC, predCrBuf, reconCr, cw, cx0, cy0, dqScratch, resScratch, reconMiniSps, reconMiniPps);
                        }
                        else
                        {
                            WriteBlock(predCrBuf, 4, reconCr, cw, cx0, cy0);
                        }
                    }

                    bool isLast = (cx == ctbsW - 1 && cy == ctbsH - 1);
                    cabac.EncodeTerminate(isLast ? 1 : 0);
                }
            }

            byte[] cabacBytes = cabac.Finish();
            byte[] rbsp = new byte[headerBytes.Length + cabacBytes.Length];
            headerBytes.CopyTo(rbsp, 0);
            cabacBytes.CopyTo(rbsp, headerBytes.Length);

            byte[] idrNal = HevcCoreBitStream.WrapNal(HevcCoreBitStream.NalIdrWRadl, rbsp);
            byte[] primary = HevcCoreBitStream.ToLengthPrefixed(idrNal);
            return new EncodedMeta(hvcC, primary, 1, 13, 6, true);
            }
            finally
            {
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
        HevcTransformAndQuant.Dequantize(miniSps, miniPps, qCoeffs, dq, size, cIdx, true, qp, 8);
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

    private static byte[] BuildVps(int profileIdc, int profileCompat, int levelIdc, int chromaFormatIdc)
    {
        var bw = new HevcBitWriter();
        bw.WriteBits(0, 4);      // vps_video_parameter_set_id
        bw.WriteBits(3, 2);      // vps_base_layer_internal_flag, available_flag
        bw.WriteBits(0, 6);      // vps_max_layers_minus1
        bw.WriteBits(0, 3);      // vps_max_sub_layers_minus1
        bw.WriteBit(1);          // vps_temporal_id_nesting_flag
        bw.WriteBits(0xFFFF, 16);// vps_reserved_0xffff_16bits
        WriteProfileTierLevel(bw, profileIdc, profileCompat, levelIdc, chromaFormatIdc);
        bw.WriteBit(0);          // vps_sub_layer_ordering_info_present_flag
        bw.WriteUe(0);           // vps_max_dec_pic_buffering_minus1
        bw.WriteUe(0);           // vps_max_num_reorder_pics
        bw.WriteUe(0);           // vps_max_latency_increase_plus1
        bw.WriteBits(0, 6);      // vps_max_layer_id
        bw.WriteUe(0);           // vps_num_layer_sets_minus1
        bw.WriteBit(0);          // vps_timing_info_present_flag
        bw.WriteBit(0);          // vps_extension_flag
        bw.WriteRbspTrailingBits();
        return HevcCoreBitStream.WrapNal(HevcCoreBitStream.NalVps, bw.ToArray());
    }

    private static byte[] BuildSps(
        int width, int height, int cropRight, int cropBottom, int chromaFormatIdc,
        int profileIdc, int profileCompat, int levelIdc,
        int log2MinCb, int log2DiffMaxMinCb,
        bool pcmEnabled, int log2MinPcm, int log2DiffMaxMinPcm,
        bool saoEnabled, int matrixCoefficients, bool fullRange)
    {
        var bw = new HevcBitWriter();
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

        bw.WriteBit(0); // sps_extension_present_flag
        bw.WriteRbspTrailingBits();
        return HevcCoreBitStream.WrapNal(HevcCoreBitStream.NalSps, bw.ToArray());
    }

    private static byte[] BuildPps(int initQp, bool deblockingDisabled, bool signDataHiding)
    {
        var bw = new HevcBitWriter();
        bw.WriteUe(0); // pps_pic_parameter_set_id
        bw.WriteUe(0); // pps_seq_parameter_set_id
        bw.WriteBit(0); // dependent_slice_segments_enabled_flag
        bw.WriteBit(0); // output_flag_present_flag
        bw.WriteBits(0, 3); // num_extra_slice_header_bits
        bw.WriteBit(signDataHiding ? 1 : 0);
        bw.WriteBit(0); // cabac_init_present_flag
        bw.WriteUe(0); // num_ref_idx_l0_default_active_minus1
        bw.WriteUe(0); // num_ref_idx_l1_default_active_minus1
        bw.WriteSe(initQp - 26);
        bw.WriteBit(0); // constrained_intra_pred_flag
        bw.WriteBit(0); // transform_skip_enabled_flag
        bw.WriteBit(0); // cu_qp_delta_enabled_flag
        bw.WriteSe(0); // pps_cb_qp_offset
        bw.WriteSe(0); // pps_cr_qp_offset
        bw.WriteBit(0); // pps_slice_chroma_qp_offsets_present_flag
        bw.WriteBit(0); // weighted_pred_flag
        bw.WriteBit(0); // weighted_bipred_flag
        bw.WriteBit(0); // transquant_bypass_enabled_flag
        bw.WriteBit(0); // tiles_enabled_flag
        bw.WriteBit(0); // entropy_coding_sync_enabled_flag
        bw.WriteBit(1); // pps_loop_filter_across_slices_enabled_flag
        bw.WriteBit(1); // deblocking_filter_control_present_flag
        bw.WriteBit(0); // deblocking_filter_override_enabled_flag
        bw.WriteBit(deblockingDisabled ? 1 : 0);
        if (!deblockingDisabled) { bw.WriteSe(0); bw.WriteSe(0); }
        bw.WriteBit(0); // pps_scaling_list_data_present_flag
        bw.WriteBit(0); // lists_modification_present_flag
        bw.WriteUe(0); // log2_parallel_merge_level_minus2
        bw.WriteBit(0); // slice_segment_header_extension_present_flag
        bw.WriteBit(0); // pps_extension_present_flag
        bw.WriteRbspTrailingBits();
        return HevcCoreBitStream.WrapNal(HevcCoreBitStream.NalPps, bw.ToArray());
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
}
