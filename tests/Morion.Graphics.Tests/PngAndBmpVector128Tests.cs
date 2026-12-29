using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 Wave C PNG 濾波／反濾波／打包、Adler-32 與 BMP BGR24/BGRA32 解碼之跨平台 Vector128 路徑
/// 在所有尾端長度、精確無填充緩衝區、極端 sbyte (-128) 與 Alpha 條件下與純量參考 100% 位元一致且零配置。
/// </summary>
[TestClass]
public sealed class PngAndBmpVector128Tests
{
    private static readonly int[] TailWidths = [0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 65];

    /// <summary>
    /// 測試 PNG Bpp4 四種反濾波（Up、Sub、Average、Paeth Vector128）在所有尾端寬度與混合 Alpha 下與純量參考 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_AllTailWidths_When_UnfilteringBpp4Filters_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(70001);
        bool ok = true;
        string failDetail = string.Empty;

        // Act
        foreach (int w in TailWidths)
        {
            if (w == 0) continue;
            int len = w * 4;
            byte[] src = new byte[len];
            byte[] prev = new byte[len];
            rng.NextBytes(src);
            rng.NextBytes(prev);
            for (int i = 3; i < len; i += 4)
                prev[i] = (i % 12 == 3) ? (byte)200 : (byte)255;

            byte[] outUp = new byte[len], expUp = new byte[len];
            byte[] outSub = new byte[len], expSub = new byte[len];
            byte[] outAvg = new byte[len], expAvg = new byte[len];
            byte[] outPaeth = new byte[len], expPaeth = new byte[len];

            bool aUp = PngCodec.UnfilterUpBpp4ForTest(ref MemoryMarshal.GetArrayDataReference(src), ref MemoryMarshal.GetArrayDataReference(prev), ref MemoryMarshal.GetArrayDataReference(outUp), len);
            bool eaUp = UnfilterUpBpp4Scalar(src, prev, expUp);

            uint aaSub = 0xFF000000u;
            PngCodec.UnfilterSubBpp4ForTest(ref MemoryMarshal.GetArrayDataReference(src), ref MemoryMarshal.GetArrayDataReference(outSub), len, ref aaSub);
            bool eaSub = UnfilterSubBpp4Scalar(src, expSub);

            bool aAvg = PngCodec.UnfilterAverageBpp4ForTest(ref MemoryMarshal.GetArrayDataReference(src), ref MemoryMarshal.GetArrayDataReference(prev), ref MemoryMarshal.GetArrayDataReference(outAvg), len);
            bool eaAvg = UnfilterAvgBpp4Scalar(src, prev, expAvg);

            bool aPaeth = PngCodec.UnfilterPaethBpp4Vector128ForTest(ref MemoryMarshal.GetArrayDataReference(src), ref MemoryMarshal.GetArrayDataReference(prev), ref MemoryMarshal.GetArrayDataReference(outPaeth), len);
            bool eaPaeth = UnfilterPaethBpp4Scalar(src, prev, expPaeth);

            if (!outUp.AsSpan().SequenceEqual(expUp) || aUp != eaUp) { ok = false; failDetail = $"Up w={w}"; break; }
            if (!outSub.AsSpan().SequenceEqual(expSub) || (aaSub != 0xFF000000u) != eaSub) { ok = false; failDetail = $"Sub w={w}"; break; }
            if (!outAvg.AsSpan().SequenceEqual(expAvg) || aAvg != eaAvg) { ok = false; failDetail = $"Avg w={w}"; break; }
            if (!outPaeth.AsSpan().SequenceEqual(expPaeth) || aPaeth != eaPaeth) { ok = false; failDetail = $"Paeth w={w}"; break; }
        }

        // Assert
        Assert.IsTrue(ok, $"PNG Bpp4 mismatch: {failDetail}");
    }

    /// <summary>
    /// 測試 RGB24 None/Up/Sub/Avg 反濾波與 RGBA->RGB24 打包在所有尾端寬度（精確無填充緩衝區）下與純量結果 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_ExactUnpaddedBuffersAcrossTailWidths_When_ConvertingRgb24AndRgba_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(70002);
        bool ok = true;
        string failDetail = string.Empty;

        // Act
        foreach (int w in TailWidths)
        {
            byte[] srcRgb = new byte[w * 3];
            byte[] prevRgba = new byte[w * 4];
            rng.NextBytes(srcRgb);
            rng.NextBytes(prevRgba);

            byte[] outNone = new byte[w * 4], expNone = new byte[w * 4];
            byte[] outUp = new byte[w * 4], expUp = new byte[w * 4];
            byte[] outSub = new byte[w * 4], expSub = new byte[w * 4];
            byte[] outAvg = new byte[w * 4], expAvg = new byte[w * 4];
            byte[] outPack = new byte[w * 3], expPack = new byte[w * 3];

            PngCodec.ExpandRgb24NoneToRgbaForTest(srcRgb, outNone, w);
            PngCodec.UnfilterRgb24UpToRgbaForTest(srcRgb, prevRgba, outUp, w);
            PngCodec.UnfilterRgb24SubToRgbaSimd(srcRgb, outSub, w);
            PngCodec.UnfilterRgb24AvgToRgbaSimd(srcRgb, prevRgba, outAvg, hasPrev: true, w);
            PngCodec.PackRgbaRowToRgb24ForTest(prevRgba, outPack, w);

            byte sr = 0, sg = 0, sb = 0, ar = 0, ag = 0, ab = 0;
            for (int x = 0, si = 0, di = 0; x < w; x++, si += 3, di += 4)
            {
                byte r = srcRgb[si], g = srcRgb[si + 1], b = srcRgb[si + 2];
                expNone[di] = r; expNone[di + 1] = g; expNone[di + 2] = b; expNone[di + 3] = 255;
                expUp[di] = unchecked((byte)(r + prevRgba[di]));
                expUp[di + 1] = unchecked((byte)(g + prevRgba[di + 1]));
                expUp[di + 2] = unchecked((byte)(b + prevRgba[di + 2]));
                expUp[di + 3] = 255;
                sr = unchecked((byte)(sr + r)); sg = unchecked((byte)(sg + g)); sb = unchecked((byte)(sb + b));
                expSub[di] = sr; expSub[di + 1] = sg; expSub[di + 2] = sb; expSub[di + 3] = 255;
                ar = unchecked((byte)(r + ((ar + prevRgba[di]) >> 1)));
                ag = unchecked((byte)(g + ((ag + prevRgba[di + 1]) >> 1)));
                ab = unchecked((byte)(b + ((ab + prevRgba[di + 2]) >> 1)));
                expAvg[di] = ar; expAvg[di + 1] = ag; expAvg[di + 2] = ab; expAvg[di + 3] = 255;
                expPack[si] = prevRgba[di]; expPack[si + 1] = prevRgba[di + 1]; expPack[si + 2] = prevRgba[di + 2];
            }

            if (!outNone.AsSpan().SequenceEqual(expNone)) { ok = false; failDetail = $"None w={w}"; break; }
            if (!outUp.AsSpan().SequenceEqual(expUp)) { ok = false; failDetail = $"Up w={w}"; break; }
            if (!outSub.AsSpan().SequenceEqual(expSub)) { ok = false; failDetail = $"Sub w={w}"; break; }
            if (!outAvg.AsSpan().SequenceEqual(expAvg)) { ok = false; failDetail = $"Avg w={w}"; break; }
            if (!outPack.AsSpan().SequenceEqual(expPack)) { ok = false; failDetail = $"Pack w={w}"; break; }
        }

        // Assert
        Assert.IsTrue(ok, $"RGB24 conversion mismatch: {failDetail}");
    }

    /// <summary>
    /// 測試 PNG FilterAdaptive5Row 在 bpp=3 與 bpp=4（包含極端 sbyte -128 = 0x80 值）及所有尾端寬度下與純量結果 100% 一致。
    /// </summary>
    [TestMethod]
    [DataRow(3)]
    [DataRow(4)]
    public void Given_Adaptive5RowsWithExtremeBytes_When_FilteringRow_Then_MatchesScalarBitExact(int bpp)
    {
        // Arrange
        var rng = new Random(70003 + bpp);
        bool ok = true;
        int failedW = -1;

        // Act
        foreach (int w in TailWidths)
        {
            if (w == 0) continue;
            int stride = w * bpp;
            byte[] cur = new byte[stride];
            byte[] prev = new byte[stride];
            rng.NextBytes(cur);
            rng.NextBytes(prev);
            for (int i = 0; i < stride; i += 7)
                cur[i] = 0x80; // -128 as sbyte

            byte[] dstA = new byte[stride + 1], dstS = new byte[stride + 1];
            byte[] subA = new byte[stride], upA = new byte[stride], avgA = new byte[stride], pthA = new byte[stride];
            byte[] subS = new byte[stride], upS = new byte[stride], avgS = new byte[stride], pthS = new byte[stride];

            PngCodec.FilterAdaptive5RowForTest(
                ref MemoryMarshal.GetArrayDataReference(cur),
                ref MemoryMarshal.GetArrayDataReference(prev),
                ref MemoryMarshal.GetArrayDataReference(dstA),
                ref MemoryMarshal.GetArrayDataReference(subA),
                ref MemoryMarshal.GetArrayDataReference(upA),
                ref MemoryMarshal.GetArrayDataReference(avgA),
                ref MemoryMarshal.GetArrayDataReference(pthA),
                stride, bpp, hasPrev: true);
            FilterAdaptive5RowScalar(cur, prev, dstS, subS, upS, avgS, pthS, stride, bpp);

            if (!dstA.AsSpan().SequenceEqual(dstS))
            {
                ok = false;
                failedW = w;
                break;
            }
        }

        // Assert
        Assert.IsTrue(ok, $"Adaptive5 mismatch at bpp={bpp}, w={failedW}");
    }

    /// <summary>
    /// 測試 PngFastZlib Adler-32 Vector128 路徑在所有尾端長度及跨 NMax (5552) 與全 0xFF 溢位輸入下與純量 RFC 1950 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(33)]
    [DataRow(65)]
    [DataRow(5552)]
    [DataRow(5553)]
    [DataRow(12000)]
    public void Given_RandomAndMaxByteBuffers_When_UpdatingAdler32Vector128_Then_MatchesScalarBitExact(int length)
    {
        // Arrange
        byte[] data = new byte[length];
        if (length >= 5552)
            Array.Fill(data, (byte)0xFF);
        else
            new Random(70004 + length).NextBytes(data);

        // Act
        uint actual = PngFastZlib.UpdateAdler32Vector128ForTest(0x12345678u, data);
        uint expected = PngFastZlib.ComputeAdler32(data);
        uint refScalar = UpdateAdler32Scalar(0x12345678u, data);
        uint refMain = UpdateAdler32Scalar(1u, data);

        // Assert
        Assert.IsTrue(actual == refScalar && expected == refMain, $"Adler32 mismatch at len={length}");
    }

    /// <summary>
    /// 測試 BmpDecoder BGR24 與 BGRA32（含全零 Alpha 強制不透明與混合 Alpha）在所有尾端寬度與 topDown 切換下與純量結果 100% 位元一致。
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Given_Bgr24AndBgra32RowsAcrossTailWidths_When_DecodingBmpRows_Then_MatchesScalarBitExact(bool topDown)
    {
        // Arrange
        var rng = new Random(70005 + (topDown ? 1 : 0));
        bool ok = true;
        string detail = string.Empty;

        // Act
        foreach (int w in TailWidths)
        {
            if (w == 0) continue;
            const int h = 3;
            int s24 = ((w * 3) + 3) & ~3;
            int s32 = w * 4;
            byte[] b24 = new byte[s24 * h];
            byte[] b32ZeroA = new byte[s32 * h];
            byte[] b32MixA = new byte[s32 * h];
            rng.NextBytes(b24);
            rng.NextBytes(b32ZeroA);
            rng.NextBytes(b32MixA);
            for (int i = 3; i < b32ZeroA.Length; i += 4) b32ZeroA[i] = 0;
            for (int i = 3; i < b32MixA.Length; i += 4) b32MixA[i] = (i % 12 == 3) ? (byte)128 : (byte)255;

            byte[] out24 = new byte[w * h * 4], exp24 = new byte[w * h * 4];
            byte[] outZ = new byte[w * h * 4], expZ = new byte[w * h * 4];
            byte[] outM = new byte[w * h * 4], expM = new byte[w * h * 4];

            BmpDecoder.DecodeBgr24RowsForTest(b24, 0, s24, out24, w, h, topDown);
            bool haZ = BmpDecoder.DecodeBgra32RowsForTest(b32ZeroA, 0, s32, outZ, w, h, topDown);
            bool haM = BmpDecoder.DecodeBgra32RowsForTest(b32MixA, 0, s32, outM, w, h, topDown);

            DecodeBgr24Scalar(b24, s24, exp24, w, h, topDown);
            bool ehaZ = DecodeBgra32Scalar(b32ZeroA, s32, expZ, w, h, topDown);
            bool ehaM = DecodeBgra32Scalar(b32MixA, s32, expM, w, h, topDown);

            if (!out24.AsSpan().SequenceEqual(exp24)) { ok = false; detail = $"BGR24 w={w}"; break; }
            if (!outZ.AsSpan().SequenceEqual(expZ) || haZ != ehaZ) { ok = false; detail = $"BGRA32 zeroA w={w}"; break; }
            if (!outM.AsSpan().SequenceEqual(expM) || haM != ehaM) { ok = false; detail = $"BGRA32 mixA w={w}"; break; }
        }

        // Assert
        Assert.IsTrue(ok, $"BMP mismatch: {detail}");
    }

    /// <summary>
    /// 測試 RGB24 Average 在無前一行 (hasPrev=false) 及 width=0 時與純量結果 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_Rgb24AvgWithoutPrevRow_When_UnfilteringAcrossTailWidths_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(70009);
        bool ok = true;
        int failedW = -1;

        // Act
        foreach (int w in TailWidths)
        {
            byte[] srcRgb = new byte[w * 3];
            rng.NextBytes(srcRgb);
            byte[] outAvg = new byte[w * 4];
            byte[] expAvg = new byte[w * 4];

            PngCodec.UnfilterRgb24AvgToRgbaSimd(srcRgb, ReadOnlySpan<byte>.Empty, outAvg, hasPrev: false, w);

            byte r = 0, g = 0, b = 0;
            for (int x = 0, si = 0, di = 0; x < w; x++, si += 3, di += 4)
            {
                r = unchecked((byte)(srcRgb[si] + (r >> 1)));
                g = unchecked((byte)(srcRgb[si + 1] + (g >> 1)));
                b = unchecked((byte)(srcRgb[si + 2] + (b >> 1)));
                expAvg[di] = r; expAvg[di + 1] = g; expAvg[di + 2] = b; expAvg[di + 3] = 255;
            }

            if (!outAvg.AsSpan().SequenceEqual(expAvg))
            {
                ok = false;
                failedW = w;
                break;
            }
        }

        // Assert
        Assert.IsTrue(ok, $"RGB24 Avg hasPrev=false mismatch at w={failedW}");
    }

    /// <summary>
    /// 測試 Bpp4 四種反濾波在全不透明結果下皆正確回傳 hasNonOpaqueAlpha=false。
    /// </summary>
    [TestMethod]
    public void Given_AllOpaqueBpp4Rows_When_UnfilteringAllFilters_Then_ReportsOpaqueAlpha()
    {
        // Arrange
        const int w = 33;
        const int len = w * 4;
        byte[] srcZeroAlpha = new byte[len];
        byte[] prevOpaque = new byte[len];
        new Random(70010).NextBytes(srcZeroAlpha);
        new Random(70011).NextBytes(prevOpaque);
        for (int i = 3; i < len; i += 4)
        {
            srcZeroAlpha[i] = 0;
            prevOpaque[i] = 255;
        }
        byte[] srcSubOpaque = (byte[])srcZeroAlpha.Clone();
        srcSubOpaque[3] = 255;
        byte[] srcAvgOpaque = (byte[])srcZeroAlpha.Clone();
        srcAvgOpaque[3] = 128; // pixel 0: a=0, b=255 -> avg=127, 128+127=255
        byte[] outUp = new byte[len], outSub = new byte[len], outAvg = new byte[len], outPaeth = new byte[len];
        uint alphaSub = 0xFF000000u;

        // Act
        bool naUp = PngCodec.UnfilterUpBpp4ForTest(ref MemoryMarshal.GetArrayDataReference(srcZeroAlpha), ref MemoryMarshal.GetArrayDataReference(prevOpaque), ref MemoryMarshal.GetArrayDataReference(outUp), len);
        PngCodec.UnfilterSubBpp4ForTest(ref MemoryMarshal.GetArrayDataReference(srcSubOpaque), ref MemoryMarshal.GetArrayDataReference(outSub), len, ref alphaSub);
        bool naAvg = PngCodec.UnfilterAverageBpp4ForTest(ref MemoryMarshal.GetArrayDataReference(srcAvgOpaque), ref MemoryMarshal.GetArrayDataReference(prevOpaque), ref MemoryMarshal.GetArrayDataReference(outAvg), len);
        bool naPaeth = PngCodec.UnfilterPaethBpp4Vector128ForTest(ref MemoryMarshal.GetArrayDataReference(srcZeroAlpha), ref MemoryMarshal.GetArrayDataReference(prevOpaque), ref MemoryMarshal.GetArrayDataReference(outPaeth), len);

        // Assert
        Assert.IsTrue(!naUp && alphaSub == 0xFF000000u && !naAvg && !naPaeth);
    }

    /// <summary>
    /// 測試 FilterRowBandSimd（含 Vector128 / SumAbsSigned128 與極端 0x80 位元組）在所有尾端寬度下與純量結果 100% 位元一致。
    /// </summary>
    [TestMethod]
    public void Given_RgbaRowsWithExtremeBytes_When_FilteringRowBandSimd_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(70012);
        const int height = 3;
        bool ok = true;
        int failedW = -1;

        // Act
        foreach (int w in TailWidths)
        {
            if (w == 0) continue;
            int stride = w * 4;
            int rowBytes = stride + 1;
            byte[] rgba = new byte[stride * height];
            rng.NextBytes(rgba);
            for (int i = 0; i < rgba.Length; i += 5)
                rgba[i] = 0x80; // -128 as sbyte

            byte[] actual = new byte[rowBytes * height];
            byte[] expected = new byte[rowBytes * height];
            PngCodec.FilterRowBandSimdForTest(rgba, w, height, actual);
            FilterRowBandScalar(rgba, w, height, expected);

            if (!actual.AsSpan().SequenceEqual(expected))
            {
                ok = false;
                failedW = w;
                break;
            }
        }

        // Assert
        Assert.IsTrue(ok, $"FilterRowBandSimd mismatch at w={failedW}");
    }

    private static void FilterRowBandScalar(byte[] rgba, int width, int height, byte[] outScanlines)
    {
        int stride = width * 4;
        int rowBytes = stride + 1;
        byte[] sub = new byte[stride];
        byte[] up = new byte[stride];

        for (int y = 0; y < height; y++)
        {
            int curOff = y * stride;
            int prevOff = (y - 1) * stride;
            bool hasPrev = y > 0;
            ulong sN = 0, sS = 0, sU = 0;
            for (int i = 0; i < stride; i++)
            {
                byte cv = rgba[curOff + i];
                byte av = i >= 4 ? rgba[curOff + i - 4] : (byte)0;
                sub[i] = unchecked((byte)(cv - av));
                sN += (uint)Math.Abs((int)(sbyte)cv);
                sS += (uint)Math.Abs((int)(sbyte)sub[i]);
                if (hasPrev)
                {
                    up[i] = unchecked((byte)(cv - rgba[prevOff + i]));
                    sU += (uint)Math.Abs((int)(sbyte)up[i]);
                }
            }
            byte best = 0;
            ulong bestSad = sN;
            if (sS < bestSad) { best = 1; bestSad = sS; }
            if (hasPrev && sU < bestSad) best = 2;
            int dstOff = y * rowBytes;
            outScanlines[dstOff] = best;
            ReadOnlySpan<byte> chosen = best switch { 1 => sub, 2 => up, _ => rgba.AsSpan(curOff, stride) };
            chosen.CopyTo(outScanlines.AsSpan(dstOff + 1, stride));
        }
    }

    /// <summary>
    /// 測試經過 JIT 暖機後，Wave C 全部核心（PNG 反濾波、打包、Adler-32、BMP 解碼）必須維持 0 位元組託管配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpWaveCKernels_When_ExecutingOn65Pixels_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int w = 65;
        byte[] b4a = new byte[w * 4], b4b = new byte[w * 4], b4c = new byte[w * 4];
        byte[] b3 = new byte[w * 3];
        byte[] b24 = new byte[(((w * 3) + 3) & ~3)];
        new Random(70006).NextBytes(b4a);
        new Random(70007).NextBytes(b4b);
        new Random(70008).NextBytes(b3);
        uint alpha = 0xFF000000u;

        PngCodec.UnfilterUpBpp4ForTest(ref MemoryMarshal.GetArrayDataReference(b4a), ref MemoryMarshal.GetArrayDataReference(b4b), ref MemoryMarshal.GetArrayDataReference(b4c), w * 4);
        PngCodec.UnfilterSubBpp4ForTest(ref MemoryMarshal.GetArrayDataReference(b4a), ref MemoryMarshal.GetArrayDataReference(b4c), w * 4, ref alpha);
        PngCodec.UnfilterAverageBpp4ForTest(ref MemoryMarshal.GetArrayDataReference(b4a), ref MemoryMarshal.GetArrayDataReference(b4b), ref MemoryMarshal.GetArrayDataReference(b4c), w * 4);
        PngCodec.UnfilterPaethBpp4Vector128ForTest(ref MemoryMarshal.GetArrayDataReference(b4a), ref MemoryMarshal.GetArrayDataReference(b4b), ref MemoryMarshal.GetArrayDataReference(b4c), w * 4);
        PngCodec.ExpandRgb24NoneToRgbaForTest(b3, b4c, w);
        PngCodec.UnfilterRgb24UpToRgbaForTest(b3, b4b, b4c, w);
        PngCodec.PackRgbaRowToRgb24ForTest(b4a, b3, w);
        PngFastZlib.UpdateAdler32Vector128ForTest(1u, b4a);
        BmpDecoder.DecodeBgr24RowsForTest(b24, 0, b24.Length, b4c, w, 1, true);
        BmpDecoder.DecodeBgra32RowsForTest(b4a, 0, w * 4, b4c, w, 1, true);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        PngCodec.UnfilterUpBpp4ForTest(ref MemoryMarshal.GetArrayDataReference(b4a), ref MemoryMarshal.GetArrayDataReference(b4b), ref MemoryMarshal.GetArrayDataReference(b4c), w * 4);
        PngCodec.UnfilterSubBpp4ForTest(ref MemoryMarshal.GetArrayDataReference(b4a), ref MemoryMarshal.GetArrayDataReference(b4c), w * 4, ref alpha);
        PngCodec.UnfilterAverageBpp4ForTest(ref MemoryMarshal.GetArrayDataReference(b4a), ref MemoryMarshal.GetArrayDataReference(b4b), ref MemoryMarshal.GetArrayDataReference(b4c), w * 4);
        PngCodec.UnfilterPaethBpp4Vector128ForTest(ref MemoryMarshal.GetArrayDataReference(b4a), ref MemoryMarshal.GetArrayDataReference(b4b), ref MemoryMarshal.GetArrayDataReference(b4c), w * 4);
        PngCodec.ExpandRgb24NoneToRgbaForTest(b3, b4c, w);
        PngCodec.UnfilterRgb24UpToRgbaForTest(b3, b4b, b4c, w);
        PngCodec.PackRgbaRowToRgb24ForTest(b4a, b3, w);
        PngFastZlib.UpdateAdler32Vector128ForTest(1u, b4a);
        BmpDecoder.DecodeBgr24RowsForTest(b24, 0, b24.Length, b4c, w, 1, true);
        BmpDecoder.DecodeBgra32RowsForTest(b4a, 0, w * 4, b4c, w, 1, true);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    private static bool UnfilterUpBpp4Scalar(ReadOnlySpan<byte> src, ReadOnlySpan<byte> prev, Span<byte> dst)
    {
        bool nonOpaque = false;
        for (int i = 0; i < src.Length; i++)
        {
            dst[i] = unchecked((byte)(src[i] + prev[i]));
            if ((i & 3) == 3 && dst[i] != 255) nonOpaque = true;
        }
        return nonOpaque;
    }

    private static bool UnfilterSubBpp4Scalar(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        bool nonOpaque = false;
        for (int i = 0; i < src.Length; i++)
        {
            byte a = i >= 4 ? dst[i - 4] : (byte)0;
            dst[i] = unchecked((byte)(src[i] + a));
            if ((i & 3) == 3 && dst[i] != 255) nonOpaque = true;
        }
        return nonOpaque;
    }

    private static bool UnfilterAvgBpp4Scalar(ReadOnlySpan<byte> src, ReadOnlySpan<byte> prev, Span<byte> dst)
    {
        bool nonOpaque = false;
        for (int i = 0; i < src.Length; i++)
        {
            byte a = i >= 4 ? dst[i - 4] : (byte)0;
            dst[i] = unchecked((byte)(src[i] + ((a + prev[i]) >> 1)));
            if ((i & 3) == 3 && dst[i] != 255) nonOpaque = true;
        }
        return nonOpaque;
    }

    private static bool UnfilterPaethBpp4Scalar(ReadOnlySpan<byte> src, ReadOnlySpan<byte> prev, Span<byte> dst)
    {
        bool nonOpaque = false;
        for (int i = 0; i < src.Length; i++)
        {
            byte a = i >= 4 ? dst[i - 4] : (byte)0;
            byte b = prev[i];
            byte c = i >= 4 ? prev[i - 4] : (byte)0;
            int p = a + b - c;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            byte pr = (pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c);
            dst[i] = unchecked((byte)(src[i] + pr));
            if ((i & 3) == 3 && dst[i] != 255) nonOpaque = true;
        }
        return nonOpaque;
    }

    private static void FilterAdaptive5RowScalar(
        byte[] cur, byte[] prev, byte[] dst, byte[] sub, byte[] up, byte[] avg, byte[] paeth, int stride, int bpp)
    {
        ulong sN = 0, sS = 0, sU = 0, sA = 0, sP = 0;
        for (int i = 0; i < stride; i++)
        {
            byte cv = cur[i];
            byte av = i >= bpp ? cur[i - bpp] : (byte)0;
            byte bv = prev[i];
            byte dv = i >= bpp ? prev[i - bpp] : (byte)0;
            int p = av + bv - dv;
            int pa = Math.Abs(p - av), pb = Math.Abs(p - bv), pc = Math.Abs(p - dv);
            byte pr = (pa <= pb && pa <= pc) ? av : (pb <= pc ? bv : dv);
            sub[i] = unchecked((byte)(cv - av));
            up[i] = unchecked((byte)(cv - bv));
            avg[i] = unchecked((byte)(cv - ((av + bv) >> 1)));
            paeth[i] = unchecked((byte)(cv - pr));
            sN += (uint)Math.Abs((int)(sbyte)cv);
            sS += (uint)Math.Abs((int)(sbyte)sub[i]);
            sU += (uint)Math.Abs((int)(sbyte)up[i]);
            sA += (uint)Math.Abs((int)(sbyte)avg[i]);
            sP += (uint)Math.Abs((int)(sbyte)paeth[i]);
        }
        byte best = 0;
        ulong bestSad = sN;
        if (sS < bestSad) { best = 1; bestSad = sS; }
        if (sU < bestSad) { best = 2; bestSad = sU; }
        if (sA < bestSad) { best = 3; bestSad = sA; }
        if (sP < bestSad) { best = 4; }
        dst[0] = best;
        byte[] chosen = best switch { 1 => sub, 2 => up, 3 => avg, 4 => paeth, _ => cur };
        chosen.AsSpan(0, stride).CopyTo(dst.AsSpan(1, stride));
    }

    private static uint UpdateAdler32Scalar(uint adler, ReadOnlySpan<byte> data)
    {
        uint s1 = adler & 0xFFFFu, s2 = adler >> 16;
        int i = 0;
        while (i < data.Length)
        {
            int end = Math.Min(data.Length, i + 5552);
            for (; i < end; i++) { s1 += data[i]; s2 += s1; }
            s1 %= 65521u;
            s2 %= 65521u;
        }
        return (s2 << 16) | s1;
    }

    private static void DecodeBgr24Scalar(byte[] src, int stride, byte[] dst, int w, int h, bool topDown)
    {
        for (int sy = 0; sy < h; sy++)
        {
            int dr = (topDown ? sy : h - 1 - sy) * w * 4;
            int sr = sy * stride;
            for (int x = 0; x < w; x++)
            {
                dst[dr + (x * 4)] = src[sr + (x * 3) + 2];
                dst[dr + (x * 4) + 1] = src[sr + (x * 3) + 1];
                dst[dr + (x * 4) + 2] = src[sr + (x * 3)];
                dst[dr + (x * 4) + 3] = 255;
            }
        }
    }

    private static bool DecodeBgra32Scalar(byte[] src, int stride, byte[] dst, int w, int h, bool topDown)
    {
        bool anyNonZero = false, anyNonOpaque = false;
        for (int sy = 0; sy < h; sy++)
        {
            int dr = (topDown ? sy : h - 1 - sy) * w * 4;
            int sr = sy * stride;
            for (int x = 0; x < w; x++)
            {
                byte a = src[sr + (x * 4) + 3];
                if (a != 0) anyNonZero = true;
                if (a < 255) anyNonOpaque = true;
                dst[dr + (x * 4)] = src[sr + (x * 4) + 2];
                dst[dr + (x * 4) + 1] = src[sr + (x * 4) + 1];
                dst[dr + (x * 4) + 2] = src[sr + (x * 4)];
                dst[dr + (x * 4) + 3] = a;
            }
        }
        if (!anyNonZero)
        {
            for (int i = 3; i < dst.Length; i += 4) dst[i] = 255;
            return false;
        }
        return anyNonOpaque;
    }
}
