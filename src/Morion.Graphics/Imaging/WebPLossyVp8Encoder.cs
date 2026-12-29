using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Imaging;

/// <summary>
/// 純託管 RFC 6386 Lossy WebP (<c>VP8 </c>) Keyframe 編碼器：
/// 執行 YCbCr 4:2:0 取樣、16×16 / 8×8 多模式幀內預測 (DC/V/H/TM)、4×4 FDCT / WHT、量化、自適應去區塊濾波、
/// 布林算術編碼以及 RIFF/WEBP/VP8 與 VP8X+ALPH 封裝。
/// </summary>
internal static partial class WebPLossyVp8Encoder
{
    [System.ThreadStatic] private static byte[]? t_vp8OrigY, t_vp8OrigU, t_vp8OrigV, t_vp8ReconY, t_vp8ReconU, t_vp8ReconV;
    [System.ThreadStatic] private static int[]? t_vp8TopY, t_vp8TopU, t_vp8TopV, t_vp8TopY2, t_vp8SubFlat;
    private static byte[] RentVp8B(ref byte[]? slot, int need, int pad)
    {
        byte[]? b = slot;
        if (b is not null && b.Length >= need) { slot = null; return b; }
        return need <= 2 * 1024 * 1024 ? new byte[need + pad] : ArrayPool<byte>.Shared.Rent(need);
    }
    private static void RetVp8B(ref byte[]? slot, byte[] b)
    {
        if (b.Length <= (2 * 1024 * 1024) + 512) { if (slot is null || b.Length > slot.Length) slot = b; return; }
        ArrayPool<byte>.Shared.Return(b);
    }
    private static int[] RentVp8I(ref int[]? slot, int need)
    {
        int[]? b = slot;
        if (b is not null && b.Length >= need) { slot = null; return b; }
        return need <= 16384 ? new int[need] : ArrayPool<int>.Shared.Rent(need);
    }
    private static void RetVp8I(ref int[]? slot, int[] b)
    {
        if (b.Length <= 16384) { if (slot is null || b.Length > slot.Length) slot = b; return; }
        ArrayPool<int>.Shared.Return(b);
    }
    private static readonly int[] ZigZag = [0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15];
    private static readonly int[] CoeffBands = [0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7];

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

    public static byte[] Encode(ReadOnlySpan<byte> rgbaBytes, int width, int height, int quality = 80) =>
        EncodeWithAlphaAndModes(rgbaBytes, width, height, quality);

    public static bool TryEncodeInto(ReadOnlySpan<byte> rgbaBytes, int width, int height, Span<byte> destination, out int bytesWritten, int quality = 80) =>
        TryEncodeWithAlphaAndModesInto(rgbaBytes, width, height, destination, out bytesWritten, quality);

    internal static byte[] EncodeVp8ChunkPayload(ReadOnlySpan<byte> rgbaBytes, int width, int height, int quality = 80, bool wrapRiff = false)
    {
        _ = TryEncodeVp8ChunkCore(rgbaBytes, width, height, Span<byte>.Empty, allocateArray: true, out byte[]? allocated, out _, quality, wrapRiff);
        return allocated!;
    }

    internal static bool TryEncodeVp8ChunkInto(ReadOnlySpan<byte> rgbaBytes, int width, int height, Span<byte> destination, out int bytesWritten, int quality = 80, bool wrapRiff = false) =>
        TryEncodeVp8ChunkCore(rgbaBytes, width, height, destination, allocateArray: false, out _, out bytesWritten, quality, wrapRiff);

    private static bool TryEncodeVp8ChunkCore(ReadOnlySpan<byte> rgbaBytes, int width, int height, Span<byte> destination, bool allocateArray, out byte[]? allocated, out int bytesWritten, int quality, bool wrapRiff)
    {
        if (width <= 0 || height <= 0 || width > 16383 || height > 16383)
            throw new ArgumentOutOfRangeException(nameof(width), "VP8 WebP dimensions must be between 1 and 16383.");
        if (rgbaBytes.Length < width * height * 4)
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgbaBytes));

        int q = Math.Clamp(quality, 1, 100);
        int baseQ = Math.Clamp((int)MathF.Round((100 - q) * 1.15f), 0, 127);

        int mbW = (width + 15) >> 4;
        int mbH = (height + 15) >> 4;
        int yStride = mbW * 16;
        int cStride = mbW * 8;
        int yH = mbH * 16;
        int cH = mbH * 8;

        byte[] origY = RentVp8B(ref t_vp8OrigY, yStride * yH, 64);
        byte[] origU = RentVp8B(ref t_vp8OrigU, cStride * cH, 64);
        byte[] origV = RentVp8B(ref t_vp8OrigV, cStride * cH, 128);
        byte[] reconY = RentVp8B(ref t_vp8ReconY, yStride * yH, 192);
        byte[] reconU = RentVp8B(ref t_vp8ReconU, cStride * cH, 192);
        byte[] reconV = RentVp8B(ref t_vp8ReconV, cStride * cH, 256);

        int[] topYNonZero = RentVp8I(ref t_vp8TopY, mbW * 4);
        int[] topUNonZero = RentVp8I(ref t_vp8TopU, mbW * 2);
        int[] topVNonZero = RentVp8I(ref t_vp8TopV, mbW * 2);
        int[] topY2NonZero = RentVp8I(ref t_vp8TopY2, mbW);
        int[] ySubFlat = RentVp8I(ref t_vp8SubFlat, 256);

        var part0 = new BoolEncoder(Math.Max(1024, (mbW * mbH) + 256));
        var part1 = new BoolEncoder(Math.Max(4096, width * height / 4));

        try
        {
            ConvertRgbaToYuv420Simd(rgbaBytes, width, height, yStride, yH, cStride, cH, origY, origU, origV);
            
            
            
            Array.Clear(topYNonZero, 0, mbW * 4);
            Array.Clear(topUNonZero, 0, mbW * 2);
            Array.Clear(topVNonZero, 0, mbW * 2);
            Array.Clear(topY2NonZero, 0, mbW);

            int yDcQ = DcQ[baseQ];
            int yAcQ = AcQ[baseQ];
            int y2DcQ = DcQ[baseQ] * 2;
            int y2AcQ = Math.Max(8, (AcQ[baseQ] * 155) / 100);
            int uvDcQ = DcQ[baseQ];
            int uvAcQ = Math.Max(8, (int)AcQ[baseQ]);
            var rY2Dc = new QuantRecip(y2DcQ);
            var rY2Ac = new QuantRecip(y2AcQ);
            var rYAc = new QuantRecip(yAcQ);
            var rUvDc = new QuantRecip(uvDcQ);
            var rUvAc = new QuantRecip(uvAcQ);

            part0.WriteBits(0, 1); // color_space
            part0.WriteBits(0, 1); // clamping_type
            part0.WriteBool(0, 128); // segEnabled = 0
            part0.WriteBool(0, 128); // filter_type = 0
            part0.WriteBits(Math.Clamp(baseQ / 3, 0, 48), 6); // adaptive loop_filter_level
            part0.WriteBits(0, 3); // sharpness = 0
            part0.WriteBool(0, 128); // lf_delta_enabled = 0
            part0.WriteBits(0, 2); // log2Parts = 0 (1 token partition)
            part0.WriteBits(baseQ, 7);
            for (int i = 0; i < 5; i++) part0.WriteBool(0, 128); // quant delta flags = 0
            part0.WriteBool(0, 128); // refresh_entropy_probs = 0
            WriteDefaultCoeffUpdateProbs(ref part0);
            part0.WriteBool(0, 128); // hasSkip = 0

            Span<int> leftYNonZero = stackalloc int[4];
            Span<int> leftUNonZero = stackalloc int[2];
            Span<int> leftVNonZero = stackalloc int[2];
            int leftY2NonZero = 0;
            Span<int> yDcs = stackalloc int[16];
            Span<int> y2Quant = stackalloc int[16];
            Span<int> y2Recon = stackalloc int[16];

            for (int mby = 0; mby < mbH; mby++)
            {
                leftYNonZero.Clear();
                leftUNonZero.Clear();
                leftVNonZero.Clear();
                leftY2NonZero = 0;

                for (int mbx = 0; mbx < mbW; mbx++)
                {
                    int yBaseX = mbx * 16, yBaseY = mby * 16;
                    int cBaseX = mbx * 8, cBaseY = mby * 8;
                    int yMode = ChooseBestIntraMode(origY, reconY, yStride, yBaseX, yBaseY, 16);
                    int uvMode = ChooseBestChromaIntraMode(origU, reconU, origV, reconV, cStride, cBaseX, cBaseY);
                    WriteYMode(ref part0, yMode);
                    WriteUvMode(ref part0, uvMode);

                    for (int by = 0; by < 4; by++)
                    {
                        for (int bx = 0; bx < 4; bx++)
                        {
                            int idx = (by * 4) + bx;
                            Span<int> subBlk = ySubFlat.AsSpan(idx * 16, 16);
                            
                            Fdct4x4ResidualSimd(origY, reconY, yStride, yBaseX + (bx * 4), yBaseY + (by * 4), subBlk);
                            yDcs[idx] = subBlk[0];
                        }
                    }

                    Fwht4x4Simd(yDcs, y2Quant);
                    for (int i = 0; i < 16; i++)
                    {
                        var qr = i == 0 ? rY2Dc : rY2Ac;
                        int qv = Math.Clamp(qr.Quantize(y2Quant[i]), -2047, 2047);
                        y2Quant[i] = qv;
                        y2Recon[i] = qv * qr.QStep;
                    }
                    int hasY2 = EncodeBlockCoeffs(ref part1, 1, leftY2NonZero + topY2NonZero[mbx], 0, y2Quant);
                    leftY2NonZero = hasY2;
                    topY2NonZero[mbx] = hasY2;
                    InverseWht4x4Simd(y2Recon);

                    for (int by = 0; by < 4; by++)
                    {
                        for (int bx = 0; bx < 4; bx++)
                        {
                            int idx = (by * 4) + bx;
                            Span<int> blk = ySubFlat.AsSpan(idx * 16, 16);
                            blk[0] = 0;
                            QuantizeAc15Simd(blk, rYAc);

                            int ctx = leftYNonZero[by] + topYNonZero[(mbx * 4) + bx];
                            int nz = EncodeBlockCoeffs(ref part1, 0, ctx, 1, blk);
                            leftYNonZero[by] = nz;
                            topYNonZero[(mbx * 4) + bx] = nz;

                            blk[0] = y2Recon[idx];
                            if (nz != 0)
                            {
                                if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
                                {
                                    var vQ = System.Runtime.Intrinsics.Vector256.Create(yAcQ);
                                    int dcKeep = blk[0];
                                    System.Runtime.Intrinsics.Vector256.StoreUnsafe(
                                        System.Runtime.Intrinsics.X86.Avx2.MultiplyLow(System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref blk[0]), vQ),
                                        ref blk[0]);
                                    System.Runtime.Intrinsics.Vector256.StoreUnsafe(
                                        System.Runtime.Intrinsics.X86.Avx2.MultiplyLow(System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref blk[8]), vQ),
                                        ref blk[8]);
                                    blk[0] = dcKeep;
                                }
                                else if (System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
                                {
                                    DequantizeAc15Vector128(blk, yAcQ);
                                }
                                else
                                {
                                    for (int k = 1; k < 16; k++) blk[k] *= yAcQ;
                                }
                                AddIdct4x4Simd(blk, reconY, yStride, yBaseX + (bx * 4), yBaseY + (by * 4));
                            }
                            else if (blk[0] != 0)
                            {
                                AddDcOnly4x4Simd(blk[0], reconY, yStride, yBaseX + (bx * 4), yBaseY + (by * 4));
                            }
                        }
                    }

                    EncodeChromaPlane(ref part1, rUvDc, rUvAc, origU, reconU, cStride, cBaseX, cBaseY, leftUNonZero, topUNonZero, mbx * 2);
                    EncodeChromaPlane(ref part1, rUvDc, rUvAc, origV, reconV, cStride, cBaseX, cBaseY, leftVNonZero, topVNonZero, mbx * 2);
                }
            }

            ReadOnlySpan<byte> p0Bytes = part0.FlushSpan();
            ReadOnlySpan<byte> p1Bytes = part1.FlushSpan();
            if (p0Bytes.Length > 0x7FFFF)
                throw new InvalidOperationException($"VP8 partition 0 size ({p0Bytes.Length}) exceeds 19-bit frame tag limit (524,287 bytes).");

            int vp8Len = 10 + p0Bytes.Length + p1Bytes.Length;
            int pad = wrapRiff ? (vp8Len & 1) : 0;
            int off = wrapRiff ? 20 : 0;
            int totalLen = off + vp8Len + pad;
            Span<byte> outSpan;
            if (allocateArray)
            {
                allocated = GC.AllocateUninitializedArray<byte>(totalLen);
                outSpan = allocated;
            }
            else
            {
                allocated = null;
                if (destination.Length < totalLen)
                {
                    bytesWritten = 0;
                    return false;
                }
                outSpan = destination.Slice(0, totalLen);
            }
            if (wrapRiff)
            {
                "RIFF"u8.CopyTo(outSpan.Slice(0, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(outSpan.Slice(4, 4), (uint)(12 + vp8Len + pad));
                "WEBP"u8.CopyTo(outSpan.Slice(8, 4));
                "VP8 "u8.CopyTo(outSpan.Slice(12, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(outSpan.Slice(16, 4), (uint)vp8Len);
                if (pad != 0) outSpan[totalLen - 1] = 0;
            }
            Span<byte> vp = outSpan.Slice(off, vp8Len);

            uint frameTag = ((uint)p0Bytes.Length << 5) | (1u << 4);
            vp[0] = (byte)(frameTag & 0xFF);
            vp[1] = (byte)((frameTag >> 8) & 0xFF);
            vp[2] = (byte)((frameTag >> 16) & 0xFF);
            vp[3] = 0x9D; vp[4] = 0x01; vp[5] = 0x2A;
            BinaryPrimitives.WriteUInt16LittleEndian(vp.Slice(6, 2), (ushort)width);
            BinaryPrimitives.WriteUInt16LittleEndian(vp.Slice(8, 2), (ushort)height);

            p0Bytes.CopyTo(vp.Slice(10));
            p1Bytes.CopyTo(vp.Slice(10 + p0Bytes.Length));
            bytesWritten = totalLen;
            return true;
        }
        finally
        {
            part0.Dispose();
            part1.Dispose();
            RetVp8B(ref t_vp8OrigY, origY);
            RetVp8B(ref t_vp8OrigU, origU);
            RetVp8B(ref t_vp8OrigV, origV);
            RetVp8B(ref t_vp8ReconY, reconY);
            RetVp8B(ref t_vp8ReconU, reconU);
            RetVp8B(ref t_vp8ReconV, reconV);
            RetVp8I(ref t_vp8TopY, topYNonZero);
            RetVp8I(ref t_vp8TopU, topUNonZero);
            RetVp8I(ref t_vp8TopV, topVNonZero);
            RetVp8I(ref t_vp8TopY2, topY2NonZero);
            RetVp8I(ref t_vp8SubFlat, ySubFlat);
        }
    }

    private static void EncodeChromaPlane(
        ref BoolEncoder tok, QuantRecip rDc, QuantRecip rAc,
        byte[] orig, byte[] recon, int stride, int baseX, int baseY,
        scoped Span<int> leftNz, int[] topNz, int topBase)
    {
        Span<int> blk = stackalloc int[16];
        for (int by = 0; by < 2; by++)
        {
            for (int bx = 0; bx < 2; bx++)
            {
                
                int px = baseX + (bx * 4), py = baseY + (by * 4);
                Fdct4x4ResidualSimd(orig, recon, stride, px, py, blk);
                int dcQ = Math.Clamp(rDc.Quantize(blk[0]), -2047, 2047);
                QuantizeAc15Simd(blk, rAc);
                blk[0] = dcQ;

                int ctx = leftNz[by] + topNz[topBase + bx];
                int nz = EncodeBlockCoeffs(ref tok, 2, ctx, 0, blk);
                leftNz[by] = nz;
                topNz[topBase + bx] = nz;

                if (nz != 0)
                {
                    blk[0] *= rDc.QStep;
                    if (System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
                        DequantizeAc15Vector128(blk, rAc.QStep);
                    else
                        for (int k = 1; k < 16; k++) blk[k] *= rAc.QStep;
                    AddIdct4x4Simd(blk, recon, stride, px, py);
                }
            }
        }
    }

    private static void WriteDefaultCoeffUpdateProbs(ref BoolEncoder part0) =>
        part0.WriteDefaultCoeffProbsFast();

    private static ReadOnlySpan<byte> Cat0Probs => [173, 148, 140];
    private static ReadOnlySpan<byte> Cat1Probs => [176, 155, 140, 135];
    private static ReadOnlySpan<byte> Cat2Probs => [180, 157, 141, 134, 130];
    private static ReadOnlySpan<byte> Cat3Probs => [254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129];
    private static ReadOnlySpan<byte> Small7to10Probs => [165, 145];

    private static int EncodeBlockCoeffs(ref BoolEncoder br, int planeType, int ctx, int first, ReadOnlySpan<int> qCoeffs)
    {
        ref int qRef = ref MemoryMarshal.GetReference(qCoeffs);
        ref int zzRef = ref MemoryMarshal.GetArrayDataReference(ZigZag);
        ref int bandRef = ref MemoryMarshal.GetArrayDataReference(CoeffBands);
        ref byte probsRef = ref MemoryMarshal.GetArrayDataReference(WebPVp8Tables.DefaultCoeffProbs);

        int lastNz = -1;
        for (int i = 15; i >= first; i--)
        {
            if (Unsafe.Add(ref qRef, Unsafe.Add(ref zzRef, i)) != 0) { lastNz = i; break; }
        }

        int planeBase = planeType * 264;
        int c = Math.Clamp(ctx, 0, 2);
        if (lastNz < first)
        {
            int eobOff = planeBase + (Unsafe.Add(ref bandRef, first) * 33) + (c * 11);
            br.WriteBool(0, Unsafe.Add(ref probsRef, eobOff)); // immediate EOB
            return 0;
        }

        int prevZero = 0;
        for (int i = first; i <= lastNz; i++)
        {
            int baseOff = planeBase + (Unsafe.Add(ref bandRef, i) * 33) + (c * 11);
            ref byte p = ref Unsafe.Add(ref probsRef, baseOff);
            if (prevZero == 0) br.WriteBool(1, p); // not EOB

            int v = Unsafe.Add(ref qRef, Unsafe.Add(ref zzRef, i));
            if (v == 0)
            {
                br.WriteBool(0, Unsafe.Add(ref p, 1));
                c = 0;
                prevZero = 1;
                continue;
            }

            br.WriteBool(1, Unsafe.Add(ref p, 1));
            prevZero = 0;
            int sign = v < 0 ? 1 : 0;
            int mag = Math.Abs(v);
            if (mag == 1)
            {
                br.WriteBool(0, Unsafe.Add(ref p, 2));
                c = 1;
            }
            else
            {
                br.WriteBool(1, Unsafe.Add(ref p, 2));
                c = 2;
                if (mag <= 4)
                {
                    br.WriteBool(0, Unsafe.Add(ref p, 3));
                    if (mag == 2) br.WriteBool(0, Unsafe.Add(ref p, 4));
                    else
                    {
                        br.WriteBool(1, Unsafe.Add(ref p, 4));
                        br.WriteBool(mag == 3 ? 0 : 1, Unsafe.Add(ref p, 5));
                    }
                }
                else if (mag <= 10)
                {
                    br.WriteBool(1, Unsafe.Add(ref p, 3));
                    br.WriteBool(0, Unsafe.Add(ref p, 6));
                    if (mag <= 6)
                    {
                        br.WriteBool(0, Unsafe.Add(ref p, 7));
                        br.WriteBool(mag - 5, 159);
                    }
                    else
                    {
                        br.WriteBool(1, Unsafe.Add(ref p, 7));
                        WriteExtraBits(ref br, mag - 7, Small7to10Probs);
                    }
                }
                else
                {
                    br.WriteBool(1, Unsafe.Add(ref p, 3));
                    br.WriteBool(1, Unsafe.Add(ref p, 6));
                    int cat = mag < 19 ? 0 : mag < 35 ? 1 : mag < 67 ? 2 : 3;
                    int b8 = (cat >> 1) & 1;
                    br.WriteBool(b8, Unsafe.Add(ref p, 8));
                    br.WriteBool(cat & 1, Unsafe.Add(ref p, 9 + b8));
                    switch (cat)
                    {
                        case 0: WriteExtraBits(ref br, mag - 11, Cat0Probs); break;
                        case 1: WriteExtraBits(ref br, mag - 19, Cat1Probs); break;
                        case 2: WriteExtraBits(ref br, mag - 35, Cat2Probs); break;
                        default: WriteExtraBits(ref br, mag - 67, Cat3Probs); break;
                    }
                }
            }
            br.WriteBool(sign, 128);
        }

        if (lastNz < 15)
        {
            int eobOff = planeBase + (Unsafe.Add(ref bandRef, lastNz + 1) * 33) + (c * 11);
            br.WriteBool(0, Unsafe.Add(ref probsRef, eobOff)); // EOB after last non-zero
        }
        return 1;
    }

    private static void WriteExtraBits(ref BoolEncoder br, int val, ReadOnlySpan<byte> probs)
    {
        for (int i = probs.Length - 1; i >= 0; i--)
            br.WriteBool((val >> i) & 1, probs[probs.Length - 1 - i]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void DequantizeAc15Vector128(Span<int> blk, int qStep)
    {
        ref int bRef = ref MemoryMarshal.GetReference(blk);
        int dcKeep = bRef;
        System.Runtime.Intrinsics.Vector128<int> vQ = System.Runtime.Intrinsics.Vector128.Create(qStep);
        System.Runtime.Intrinsics.Vector128.StoreUnsafe(System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref bRef, 0) * vQ, ref bRef, 0);
        System.Runtime.Intrinsics.Vector128.StoreUnsafe(System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref bRef, 4) * vQ, ref bRef, 4);
        System.Runtime.Intrinsics.Vector128.StoreUnsafe(System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref bRef, 8) * vQ, ref bRef, 8);
        System.Runtime.Intrinsics.Vector128.StoreUnsafe(System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref bRef, 12) * vQ, ref bRef, 12);
        bRef = dcKeep;
    }

    internal static int QuantizeSigned(int val, int qStep)
    {
        if (qStep <= 0) return val;
        int sign = val < 0 ? -1 : 1;
        return sign * ((Math.Abs(val) + (qStep >> 1)) / qStep);
    }

    private static void ConvertRgbaToYuv420(
        ReadOnlySpan<byte> rgba, int w, int h, int yStride, int yH, int cStride, int cH,
        byte[] yPlane, byte[] uPlane, byte[] vPlane)
    {
        for (int y = 0; y < yH; y++)
        {
            int sy = Math.Min(y, h - 1);
            int yRow = y * yStride;
            for (int x = 0; x < yStride; x++)
            {
                int sx = Math.Min(x, w - 1);
                int o = ((sy * w) + sx) * 4;
                int r = rgba[o], g = rgba[o + 1], b = rgba[o + 2];
                yPlane[yRow + x] = ClampByte((int)MathF.Round(16f + (0.256788f * r) + (0.504129f * g) + (0.097906f * b)));
            }
        }

        for (int y = 0; y < cH; y++)
        {
            int sy0 = Math.Min(y * 2, h - 1);
            int sy1 = Math.Min((y * 2) + 1, h - 1);
            int cRow = y * cStride;
            for (int x = 0; x < cStride; x++)
            {
                int sx0 = Math.Min(x * 2, w - 1);
                int sx1 = Math.Min((x * 2) + 1, w - 1);
                int o00 = ((sy0 * w) + sx0) * 4;
                int o01 = ((sy0 * w) + sx1) * 4;
                int o10 = ((sy1 * w) + sx0) * 4;
                int o11 = ((sy1 * w) + sx1) * 4;
                float r = (rgba[o00] + rgba[o01] + rgba[o10] + rgba[o11]) * 0.25f;
                float g = (rgba[o00 + 1] + rgba[o01 + 1] + rgba[o10 + 1] + rgba[o11 + 1]) * 0.25f;
                float b = (rgba[o00 + 2] + rgba[o01 + 2] + rgba[o10 + 2] + rgba[o11 + 2]) * 0.25f;
                uPlane[cRow + x] = ClampByte((int)MathF.Round(128f - (0.148223f * r) - (0.290993f * g) + (0.439216f * b)));
                vPlane[cRow + x] = ClampByte((int)MathF.Round(128f + (0.439216f * r) - (0.367788f * g) - (0.071427f * b)));
            }
        }
    }

    private static void PredictDcNxN(byte[] plane, int stride, int x, int y, int n)
    {
        int sum = 0, cnt = 0;
        if (y > 0) { for (int i = 0; i < n; i++) sum += plane[((y - 1) * stride) + x + i]; cnt += n; }
        if (x > 0) { for (int i = 0; i < n; i++) sum += plane[((y + i) * stride) + x - 1]; cnt += n; }
        byte dc = cnt == 0 ? (byte)128 : (byte)((sum + (cnt >> 1)) / cnt);
        for (int r = 0; r < n; r++) Array.Fill(plane, dc, ((y + r) * stride) + x, n);
    }

    internal static void Fdct4x4Residual(byte[] orig, byte[] pred, int stride, int px, int py, Span<int> output)
    {
        Span<int> tmp = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int off = ((py + i) * stride) + px;
            int p0 = (orig[off] - pred[off]) * 8;
            int p1 = (orig[off + 1] - pred[off + 1]) * 8;
            int p2 = (orig[off + 2] - pred[off + 2]) * 8;
            int p3 = (orig[off + 3] - pred[off + 3]) * 8;

            int a1 = p0 + p3, b1 = p1 + p2, c1 = p1 - p2, d1 = p0 - p3;
            int o = i * 4;
            tmp[o] = a1 + b1;
            tmp[o + 1] = ((c1 * 2217) + (d1 * 5352) + 1812) >> 12;
            tmp[o + 2] = a1 - b1;
            tmp[o + 3] = ((d1 * 2217) - (c1 * 5352) + 937) >> 12;
        }
        for (int i = 0; i < 4; i++)
        {
            int a1 = tmp[i] + tmp[12 + i];
            int b1 = tmp[4 + i] + tmp[8 + i];
            int c1 = tmp[4 + i] - tmp[8 + i];
            int d1 = tmp[i] - tmp[12 + i];
            output[i] = (a1 + b1 + 7) >> 4;
            output[4 + i] = (((c1 * 2217) + (d1 * 5352) + 12000) >> 16) + (d1 != 0 ? 1 : 0);
            output[8 + i] = (a1 - b1 + 7) >> 4;
            output[12 + i] = ((d1 * 2217) - (c1 * 5352) + 51000) >> 16;
        }
    }

    private static void Fwht4x4(ReadOnlySpan<int> input, Span<int> output)
    {
        Span<int> tmp = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int o = i * 4;
            int a = input[o] + input[o + 3], b = input[o + 1] + input[o + 2];
            int c = input[o + 1] - input[o + 2], d = input[o] - input[o + 3];
            tmp[o] = a + b; tmp[o + 1] = c + d; tmp[o + 2] = a - b; tmp[o + 3] = d - c;
        }
        for (int i = 0; i < 4; i++)
        {
            int a = tmp[i] + tmp[12 + i], b = tmp[4 + i] + tmp[8 + i];
            int c = tmp[4 + i] - tmp[8 + i], d = tmp[i] - tmp[12 + i];
            output[i] = (a + b + 1) >> 1;
            output[4 + i] = (c + d + 1) >> 1;
            output[8 + i] = (a - b + 1) >> 1;
            output[12 + i] = (d - c + 1) >> 1;
        }
    }

    private static void InverseWht4x4(Span<int> input)
    {
        Span<int> tmp = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int o = i * 4;
            int a = input[o] + input[o + 3], b = input[o + 1] + input[o + 2];
            int c = input[o + 1] - input[o + 2], d = input[o] - input[o + 3];
            tmp[o] = a + b; tmp[o + 1] = c + d; tmp[o + 2] = a - b; tmp[o + 3] = d - c;
        }
        for (int i = 0; i < 4; i++)
        {
            int a = tmp[i] + tmp[12 + i], b = tmp[4 + i] + tmp[8 + i];
            int c = tmp[4 + i] - tmp[8 + i], d = tmp[i] - tmp[12 + i];
            input[i] = (a + b + 3) >> 3; input[4 + i] = (c + d + 3) >> 3;
            input[8 + i] = (a - b + 3) >> 3; input[12 + i] = (d - c + 3) >> 3;
        }
    }

    internal static void AddIdct4x4(ReadOnlySpan<int> input, byte[] plane, int stride, int px, int py)
    {
        const int cospi8 = 20091, sinpi8 = 35468;
        Span<int> tmp = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int a1 = input[i] + input[8 + i], b1 = input[i] - input[8 + i];
            int c1 = ((input[4 + i] * sinpi8) >> 16) - (input[12 + i] + ((input[12 + i] * cospi8) >> 16));
            int d1 = (input[4 + i] + ((input[4 + i] * cospi8) >> 16)) + ((input[12 + i] * sinpi8) >> 16);
            tmp[i] = a1 + d1; tmp[4 + i] = b1 + c1; tmp[8 + i] = b1 - c1; tmp[12 + i] = a1 - d1;
        }
        for (int i = 0; i < 4; i++)
        {
            int o = i * 4;
            int a1 = tmp[o] + tmp[o + 2], b1 = tmp[o] - tmp[o + 2];
            int c1 = ((tmp[o + 1] * sinpi8) >> 16) - (tmp[o + 3] + ((tmp[o + 3] * cospi8) >> 16));
            int d1 = (tmp[o + 1] + ((tmp[o + 1] * cospi8) >> 16)) + ((tmp[o + 3] * sinpi8) >> 16);
            int rowOff = ((py + i) * stride) + px;
            plane[rowOff] = ClampByte(plane[rowOff] + ((a1 + d1 + 4) >> 3));
            plane[rowOff + 1] = ClampByte(plane[rowOff + 1] + ((b1 + c1 + 4) >> 3));
            plane[rowOff + 2] = ClampByte(plane[rowOff + 2] + ((b1 - c1 + 4) >> 3));
            plane[rowOff + 3] = ClampByte(plane[rowOff + 3] + ((a1 - d1 + 4) >> 3));
        }
    }

    private static byte ClampByte(int v) => (byte)(v < 0 ? 0 : (v > 255 ? 255 : v));

    internal static byte[] EncodeBoolSequenceForTest(ReadOnlySpan<(int Bit, int Prob)> symbols)
    {
        var enc = new BoolEncoder(Math.Max(64, symbols.Length));
        try
        {
            for (int i = 0; i < symbols.Length; i++)
                enc.WriteBool(symbols[i].Bit, symbols[i].Prob);
            return enc.FlushSpan().ToArray();
        }
        finally
        {
            enc.Dispose();
        }
    }

    private struct BoolEncoder(int initialCapacity) : IDisposable
    {
        private byte[] _buf = ArrayPool<byte>.Shared.Rent(initialCapacity);
        private int _len = 0;
        private ulong _low = 0;
        private uint _range = 255u;
        private int _count = -24;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EmitByte(byte b)
        {
            if (_len == _buf.Length)
            {
                byte[] grown = ArrayPool<byte>.Shared.Rent(_buf.Length * 2);
                _buf.AsSpan(0, _len).CopyTo(grown);
                ArrayPool<byte>.Shared.Return(_buf);
                _buf = grown;
            }
            _buf[_len++] = b;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteBool(int bit, int prob)
        {
            uint split = 1u + (((_range - 1u) * (uint)prob) >> 8);
            if (bit != 0)
            {
                _low += split;
                _range -= split;
            }
            else
            {
                _range = split;
            }

            int shift = BitOperations.LeadingZeroCount(_range) - 24;
            _range <<= shift;
            _low <<= shift;
            _count += shift;
            if (_count >= 0) FlushByte();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void FlushByte()
        {
            int shift = 24 + _count;
            uint val = (uint)(_low >> shift);
            _low &= (1UL << shift) - 1UL;
            _count -= 8;
            if ((val & 0x100u) != 0)
            {
                int idx = _len - 1;
                while (idx >= 0 && _buf[idx] == 0xFF)
                {
                    _buf[idx] = 0;
                    idx--;
                }
                if (idx >= 0) _buf[idx]++;
            }
            EmitByte((byte)val);
        }

        public void WriteDefaultCoeffProbsFast()
        {
            ulong low = _low;
            uint range = _range;
            int count = _count;
            ReadOnlySpan<byte> probs = WebPVp8Tables.CoeffUpdateProbs;
            for (int i = 0; i < probs.Length; i++)
            {
                range = 1u + (((range - 1u) * probs[i]) >> 8);
                int shift = BitOperations.LeadingZeroCount(range) - 24;
                range <<= shift;
                low <<= shift;
                count += shift;
                if (count >= 0)
                {
                    _low = low; _range = range; _count = count;
                    FlushByte();
                    low = _low; count = _count;
                }
            }
            _low = low; _range = range; _count = count;
        }

        public void WriteBits(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
                WriteBool((value >> i) & 1, 128);
        }

        public ReadOnlySpan<byte> FlushSpan()
        {
            for (int i = 0; i < 32; i++) WriteBool(0, 128);
            return _buf.AsSpan(0, _len);
        }

        public void Dispose()
        {
            if (_buf.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(_buf);
                _buf = [];
            }
            _len = 0;
        }
    }
}
