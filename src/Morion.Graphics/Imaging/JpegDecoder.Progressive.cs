using System.Buffers;
using System.Buffers.Binary;

namespace Morion.Graphics.Imaging;

public static partial class JpegDecoder
{
    internal static bool TryParseExifOrientation(ReadOnlySpan<byte> app1Seg, out EncodedOrigin orientation)
    {
        orientation = EncodedOrigin.TopLeft;
        if (app1Seg.Length < 14 || !app1Seg[..6].SequenceEqual("Exif\0\0"u8)) return false;

        ReadOnlySpan<byte> tiff = app1Seg[6..];
        bool littleEndian = tiff[0] == (byte)'I' && tiff[1] == (byte)'I';
        bool bigEndian = tiff[0] == (byte)'M' && tiff[1] == (byte)'M';
        if (!littleEndian && !bigEndian) return false;

        if (ReadTiffU16(tiff, littleEndian, 2) != 42) return false;
        uint ifd0Off = ReadTiffU32(tiff, littleEndian, 4);
        if (ifd0Off + 2 > tiff.Length) return false;

        ushort count = ReadTiffU16(tiff, littleEndian, (int)ifd0Off);
        for (int i = 0; i < count; i++)
        {
            int entry = (int)ifd0Off + 2 + (i * 12);
            if (entry + 12 > tiff.Length) break;
            ushort tag = ReadTiffU16(tiff, littleEndian, entry);
            if (tag == 0x0112)
            {
                ushort val = ReadTiffU16(tiff, littleEndian, entry + 8);
                if (val is >= 1 and <= 8)
                {
                    orientation = (EncodedOrigin)val;
                    return true;
                }
            }
        }
        return false;
    }

    private static ushort ReadTiffU16(ReadOnlySpan<byte> tiff, bool littleEndian, int off) => littleEndian
        ? BinaryPrimitives.ReadUInt16LittleEndian(tiff.Slice(off, 2))
        : BinaryPrimitives.ReadUInt16BigEndian(tiff.Slice(off, 2));

    private static uint ReadTiffU32(ReadOnlySpan<byte> tiff, bool littleEndian, int off) => littleEndian
        ? BinaryPrimitives.ReadUInt32LittleEndian(tiff.Slice(off, 4))
        : BinaryPrimitives.ReadUInt32BigEndian(tiff.Slice(off, 4));

    private static void AllocateProgressiveCoeffs(int width, int height, int maxH, int maxV, ComponentInfo[] components)
    {
        int mcuW = maxH * 8;
        int mcuH = maxV * 8;
        int mcuCols = (width + mcuW - 1) / mcuW;
        int mcuRows = (height + mcuH - 1) / mcuH;

        foreach (ComponentInfo c in components)
        {
            c.BlocksW = mcuCols * c.H;
            c.BlocksH = mcuRows * c.V;
            c.Stride = checked(c.BlocksW * 8);
            c.Plane = ArrayPool<byte>.Shared.Rent(checked(c.Stride * c.BlocksH * 8));
            c.PlaneRented = true;
            c.CoeffBlocks = new short[checked(c.BlocksW * c.BlocksH * 64)];
            c.DcPred = 0;
        }
    }

    private static bool DecodeProgressiveScan(
        ReadOnlySpan<byte> jpeg,
        ref int pos,
        ReadOnlySpan<byte> sosSeg,
        int width,
        int height,
        int maxH,
        int maxV,
        int restartInterval,
        ComponentInfo[] components,
        HuffmanTable?[] dcTables,
        HuffmanTable?[] acTables,
        out string? error)
    {
        int ns = sosSeg.Length > 0 ? sosSeg[0] : 0;
        if (ns < 1 || sosSeg.Length < 1 + (ns * 2) + 3)
        {
            error = "JPEG_DECODE_FAILED: Invalid progressive SOS header.";
            return false;
        }

        var scanComps = new ComponentInfo[ns];
        for (int i = 0; i < ns; i++)
        {
            byte cs = sosSeg[1 + (i * 2)];
            byte tdTa = sosSeg[2 + (i * 2)];
            foreach (ComponentInfo c in components)
            {
                if (c.Id == cs)
                {
                    c.DcTableId = (byte)(tdTa >> 4);
                    c.AcTableId = (byte)(tdTa & 0x0F);
                    scanComps[i] = c;
                    break;
                }
            }
            if (scanComps[i] is null)
            {
                error = "JPEG_DECODE_FAILED: Unknown component in progressive SOS.";
                return false;
            }
        }

        int specStart = sosSeg[1 + (ns * 2)];
        int specEnd = sosSeg[2 + (ns * 2)];
        if (specStart > specEnd || specEnd > 63)
        {
            error = "JPEG_DECODE_FAILED: Invalid progressive spectral selection range.";
            return false;
        }
        byte ahAl = sosSeg[3 + (ns * 2)];
        int ah = ahAl >> 4;
        int al = ahAl & 0x0F;

        foreach (ComponentInfo c in scanComps) c.DcPred = 0;
        var br = new BitReader(jpeg, pos);
        int eobRun = 0;
        int mcusUntilRestart = restartInterval;

        if (specStart == 0 && specEnd == 0)
        {
            // DC scan (interleaved or single)
            int mcuW = maxH * 8, mcuH = maxV * 8;
            int mcuCols = ns == 1 ? (int)Math.Ceiling((double)width * scanComps[0].H / (maxH * 8)) : (width + mcuW - 1) / mcuW;
            int mcuRows = ns == 1 ? (int)Math.Ceiling((double)height * scanComps[0].V / (maxV * 8)) : (height + mcuH - 1) / mcuH;

            for (int my = 0; my < mcuRows; my++)
            {
                for (int mx = 0; mx < mcuCols; mx++)
                {
                    if (restartInterval > 0 && mcusUntilRestart == 0)
                    {
                        br.AlignAndConsumeRestart();
                        foreach (ComponentInfo c in scanComps) c.DcPred = 0;
                        mcusUntilRestart = restartInterval;
                    }

                    foreach (ComponentInfo c in scanComps)
                    {
                        HuffmanTable? dcHt = c.DcTableId < 4 ? dcTables[c.DcTableId] : null;
                        if (ah == 0 && dcHt is null)
                        {
                            error = "JPEG_DECODE_FAILED: Missing progressive DC Huffman table.";
                            return false;
                        }
                        int vh = ns == 1 ? 1 : c.H;
                        int vv = ns == 1 ? 1 : c.V;
                        for (int bv = 0; bv < vv; bv++)
                        {
                            for (int bh = 0; bh < vh; bh++)
                            {
                                int bx = ns == 1 ? mx : (mx * c.H) + bh;
                                int by = ns == 1 ? my : (my * c.V) + bv;
                                int blockOff = ((by * c.BlocksW) + bx) * 64;
                                if (ah == 0)
                                {
                                    int cat = br.DecodeHuffman(dcHt!);
                                    int diff = br.ReceiveExtend(cat);
                                    c.DcPred += diff;
                                    c.CoeffBlocks[blockOff] = (short)(c.DcPred << al);
                                }
                                else
                                {
                                    if (br.ReadBits(1) != 0)
                                    {
                                        c.CoeffBlocks[blockOff] |= (short)(1 << al);
                                    }
                                }
                            }
                        }
                    }
                    if (restartInterval > 0) mcusUntilRestart--;
                }
            }
        }
        else
        {
            // AC scan (single component)
            ComponentInfo c = scanComps[0];
            HuffmanTable? acHt = c.AcTableId < 4 ? acTables[c.AcTableId] : null;
            if (acHt is null)
            {
                error = "JPEG_DECODE_FAILED: Missing progressive AC Huffman table.";
                return false;
            }

            int blocksX = Math.Clamp((int)Math.Ceiling((double)width * c.H / (maxH * 8)), 1, c.BlocksW);
            int blocksY = Math.Clamp((int)Math.Ceiling((double)height * c.V / (maxV * 8)), 1, c.BlocksH);

            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    if (restartInterval > 0 && mcusUntilRestart == 0)
                    {
                        br.AlignAndConsumeRestart();
                        eobRun = 0;
                        mcusUntilRestart = restartInterval;
                    }

                    int blockOff = ((by * c.BlocksW) + bx) * 64;
                    if (ah == 0)
                    {
                        DecodeAcFirst(ref br, acHt, c.CoeffBlocks.AsSpan(blockOff, 64), specStart, specEnd, al, ref eobRun);
                    }
                    else
                    {
                        DecodeAcRefine(ref br, acHt, c.CoeffBlocks.AsSpan(blockOff, 64), specStart, specEnd, al, ref eobRun);
                    }
                    if (restartInterval > 0) mcusUntilRestart--;
                }
            }
        }

        pos = br.ByteOffset;
        error = null;
        return true;
    }

    private static void DecodeAcFirst(
        ref BitReader br, HuffmanTable acHt, Span<short> zz, int ss, int se, int al, ref int eobRun)
    {
        if (eobRun > 0)
        {
            eobRun--;
            return;
        }

        for (int k = ss; k <= se; k++)
        {
            int rs = br.DecodeHuffman(acHt);
            int r = rs >> 4;
            int s = rs & 0x0F;
            if (s == 0)
            {
                if (r == 15) { k += 15; continue; }
                eobRun = (1 << r) - 1 + br.ReadBits(r);
                break;
            }
            k += r;
            if (k <= se)
            {
                zz[k] = (short)(br.ReceiveExtend(s) << al);
            }
        }
    }

    private static void DecodeAcRefine(
        ref BitReader br, HuffmanTable acHt, Span<short> zz, int ss, int se, int al, ref int eobRun)
    {
        int p1 = 1 << al;
        int m1 = (-1) << al;
        int k = ss;

        if (eobRun == 0)
        {
            for (; k <= se; k++)
            {
                int rs = br.DecodeHuffman(acHt);
                int r = rs >> 4;
                int s = rs & 0x0F;
                int newCoeff = 0;
                if (s != 0)
                {
                    newCoeff = br.ReadBits(1) != 0 ? p1 : m1;
                }
                else if (r != 15)
                {
                    eobRun = (1 << r) + br.ReadBits(r);
                    break;
                }

                do
                {
                    if (k > se) break;
                    if (zz[k] != 0)
                    {
                        if (br.ReadBits(1) != 0 && (zz[k] & p1) == 0)
                        {
                            zz[k] += (short)(zz[k] >= 0 ? p1 : m1);
                        }
                    }
                    else
                    {
                        if (--r < 0) break;
                    }
                    k++;
                } while (k <= se);

                if (s != 0 && k <= se)
                {
                    zz[k] = (short)newCoeff;
                }
            }
        }

        if (eobRun > 0)
        {
            for (; k <= se; k++)
            {
                if (zz[k] != 0 && br.ReadBits(1) != 0 && (zz[k] & p1) == 0)
                {
                    zz[k] += (short)(zz[k] >= 0 ? p1 : m1);
                }
            }
            eobRun--;
        }
    }

    private static bool FinalizeProgressivePlanes(
        int width, int height, int maxH, int maxV, ComponentInfo[] components, int[][] qTables, out string? error)
    {
        _ = width; _ = height; _ = maxH; _ = maxV;
        Span<float> coeffs = stackalloc float[64];
        Span<byte> block8x8 = stackalloc byte[64];

        foreach (ComponentInfo c in components)
        {
            int[]? qt = c.QuantTableId < 4 ? qTables[c.QuantTableId] : null;
            if (qt is null)
            {
                error = "JPEG_DECODE_FAILED: Missing quantization table in progressive JPEG.";
                return false;
            }

            for (int by = 0; by < c.BlocksH; by++)
            {
                for (int bx = 0; bx < c.BlocksW; bx++)
                {
                    int blockOff = ((by * c.BlocksW) + bx) * 64;
                    for (int k = 0; k < 64; k++)
                    {
                        coeffs[ZigZagToNatural[k]] = c.CoeffBlocks[blockOff + k] * qt[k];
                    }
                    InverseDct8x8(coeffs, block8x8);
                    int dstX = bx * 8, dstY = by * 8;
                    for (int row = 0; row < 8; row++)
                    {
                        block8x8.Slice(row * 8, 8).CopyTo(c.Plane.AsSpan(((dstY + row) * c.Stride) + dstX, 8));
                    }
                }
            }
        }
        error = null;
        return true;
    }
}
