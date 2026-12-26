using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Morion.Graphics;
namespace Morion.Graphics.Codecs.Dng.Core;

/// <summary>純託管 Adobe DNG 1.4 (<c>II</c>/<c>MM</c>、Bayer CFA / LinearRaw、Uncompressed / Deflate) 編碼器。</summary>
public static partial class DngSpecEncoder
{
    [ThreadStatic]
    private static MemoryStream? t_deflateStream;

    public static byte[] Encode(
        ReadOnlySpan<byte> rgba, int width, int height,
        bool bayerCfa = true, bool useDeflate = false, bool bigEndian = false, int orientation = 1)
    {
        _ = TryEncodeCore(rgba, width, height, Span<byte>.Empty, allocateArray: true, out byte[]? allocated, out _, bayerCfa, useDeflate, bigEndian, orientation);
        return allocated!;
    }

    public static bool TryEncodeInto(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, out int bytesWritten,
        bool bayerCfa = true, bool useDeflate = false, bool bigEndian = false, int orientation = 1) =>
        TryEncodeCore(rgba, width, height, destination, allocateArray: false, out _, out bytesWritten, bayerCfa, useDeflate, bigEndian, orientation);

    private static bool TryEncodeCore(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, bool allocateArray,
        out byte[]? allocated, out int bytesWritten,
        bool bayerCfa, bool useDeflate, bool bigEndian, int orientation)
    {
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
            throw new ArgumentOutOfRangeException(nameof(width), "DNG dimensions must be between 1 and 16384.");
        int rgbaNeed = width * height * 4;
        if (rgba.Length < rgbaNeed)
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));

        int spp = bayerCfa ? 1 : 3;
        int rawLen = checked(width * height * spp * 2);
        byte[] rentedRaw = ArrayPool<byte>.Shared.Rent(rawLen);
        bool parallel = MorionExecutionOptions.EnableIntraImageMultiThreading && height >= 16 && (long)width * height >= 32768 && Environment.ProcessorCount > 1;
        byte[]? rentedRgba = null;
        try
        {
            if (parallel)
            {
                rentedRgba = ArrayPool<byte>.Shared.Rent(rgbaNeed);
                rgba[..rgbaNeed].CopyTo(rentedRgba);
                PackRowsParallel(rentedRgba, rgbaNeed, rentedRaw, width, height, bayerCfa, bigEndian);
            }
            else
            {
                PackRows(rgba, rentedRaw, width, 0, height, bayerCfa, bigEndian);
            }

            if (useDeflate)
            {
                MemoryStream ms = t_deflateStream ??= new MemoryStream(Math.Max(1024, rawLen / 2));
                ms.SetLength(0);
                using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                    zs.Write(rentedRaw, 0, rawLen);
                ReadOnlySpan<byte> deflated = ms.TryGetBuffer(out ArraySegment<byte> seg) ? seg.AsSpan() : ms.ToArray();
                bool okDef = TryBuildTiffDngContainer(width, height, spp, 8, bayerCfa, bigEndian, orientation, deflated, destination, allocateArray, out allocated, out bytesWritten);
                if (ms.Capacity > 1_048_576) t_deflateStream = null;
                return okDef;
            }

            return TryBuildTiffDngContainer(width, height, spp, 1, bayerCfa, bigEndian, orientation, rentedRaw.AsSpan(0, rawLen), destination, allocateArray, out allocated, out bytesWritten);
        }
        finally
        {
            if (rentedRgba is not null) ArrayPool<byte>.Shared.Return(rentedRgba);
            ArrayPool<byte>.Shared.Return(rentedRaw);
        }
    }

    private static void PackRowsParallel(
        byte[] srcCopy, int rgbaNeed, byte[] rawBytes, int width, int height, bool bayerCfa, bool bigEndian)
    {
        int strips = Math.Max(1, Math.Min(Environment.ProcessorCount, height / 8));
        int rowsPerStrip = (height + strips - 1) / strips;
        Parallel.For(0, strips, s =>
        {
            int y0 = s * rowsPerStrip;
            int y1 = Math.Min(height, y0 + rowsPerStrip);
            PackRows(srcCopy.AsSpan(0, rgbaNeed), rawBytes, width, y0, y1, bayerCfa, bigEndian);
        });
    }

    private static void PackRows(
        ReadOnlySpan<byte> rgba, byte[] rawBytes, int width, int y0, int y1, bool bayerCfa, bool bigEndian)
    {
        ref byte srcRef = ref MemoryMarshal.GetReference(rgba);
        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(rawBytes);

        if (bayerCfa)
        {
            ref ushort dst16 = ref Unsafe.As<byte, ushort>(ref dstRef);
            for (int y = y0; y < y1; y++)
            {
                int rowPx = y * width;
                int srcRow = rowPx * 4;
                bool evenY = (y & 1) == 0;
                for (int x = 0; x < width; x++)
                {
                    int o = srcRow + (x * 4);
                    int ch = evenY ? ((x & 1) == 0 ? 0 : 1) : ((x & 1) == 0 ? 1 : 2);
                    Unsafe.Add(ref dst16, rowPx + x) = DngDemosaicAndColor.SrgbByteToLinearU16(Unsafe.Add(ref srcRef, o + ch), bigEndian);
                }
            }
        }
        else
        {
            ref ushort dst16 = ref Unsafe.As<byte, ushort>(ref dstRef);
            for (int y = y0; y < y1; y++)
            {
                int rowPx = y * width;
                int srcRow = rowPx * 4;
                for (int x = 0; x < width; x++)
                {
                    int o = srcRow + (x * 4);
                    int bo = (rowPx + x) * 3;
                    Unsafe.Add(ref dst16, bo) = DngDemosaicAndColor.SrgbByteToLinearU16(Unsafe.Add(ref srcRef, o), bigEndian);
                    Unsafe.Add(ref dst16, bo + 1) = DngDemosaicAndColor.SrgbByteToLinearU16(Unsafe.Add(ref srcRef, o + 1), bigEndian);
                    Unsafe.Add(ref dst16, bo + 2) = DngDemosaicAndColor.SrgbByteToLinearU16(Unsafe.Add(ref srcRef, o + 2), bigEndian);
                }
            }
        }
    }

    private static ReadOnlySpan<byte> UniqueCameraModelAscii => "Morion Graphics\0"u8;

    // Exact D50 CIE XYZ -> Linear sRGB matrix (numerator / 10_000_000) so Invert(ColorMatrix1) * xyzToSrgb = Identity.
    private static readonly int[] ColorMatrix1Numerators =
    [
         31338561, -16168667, -4906146,
         -9787684,  19161415,   334540,
           719453,  -2289914, 14052427
    ];

    private static bool TryBuildTiffDngContainer(
        int width, int height, int spp, ushort compression, bool bayerCfa, bool bigEndian, int orientation,
        ReadOnlySpan<byte> stripPayload, Span<byte> destination, bool allocateArray, out byte[]? allocated, out int bytesWritten)
    {
        int entryCount = bayerCfa ? 20 : 18;
        Span<(ushort Tag, ushort Type, uint Count, uint ValueOrOffset, byte ExtKind)> entries = stackalloc (ushort, ushort, uint, uint, byte)[entryCount];
        // ExtKind: 0=inline, 1=stripPayload, 2=bpsExt(6 bytes), 3=cfaPattern(4 inline), 4=dngVersion(4 inline),
        //          5=uniqueCameraModel(16 bytes), 6=colorMatrix1(72 bytes), 7=asShotNeutral(24 bytes)
        int e = 0;
        entries[e++] = (0x00FE, 4, 1, 0, 0);
        entries[e++] = (0x0100, 4, 1, (uint)width, 0);
        entries[e++] = (0x0101, 4, 1, (uint)height, 0);
        entries[e++] = (0x0102, 3, (uint)spp, spp == 1 ? 16u : 0u, spp == 1 ? (byte)0 : (byte)2);
        entries[e++] = (0x0103, 3, 1, compression, 0);
        entries[e++] = (0x0106, 3, 1, bayerCfa ? 32803u : 34892u, 0);
        entries[e++] = (0x0111, 4, 1, 0, 1);
        entries[e++] = (0x0112, 3, 1, (uint)Math.Clamp(orientation, 1, 8), 0);
        entries[e++] = (0x0115, 3, 1, (uint)spp, 0);
        entries[e++] = (0x0116, 4, 1, (uint)height, 0);
        entries[e++] = (0x0117, 4, 1, (uint)stripPayload.Length, 0);
        entries[e++] = (0x011C, 3, 1, 1, 0);
        if (bayerCfa)
        {
            entries[e++] = (0x828D, 3, 2, 0x00020002u, 0);
            entries[e++] = (0x828E, 1, 4, 0, 3);
        }
        entries[e++] = (0xC612, 1, 4, 0, 4);
        entries[e++] = (0xC614, 2, (uint)UniqueCameraModelAscii.Length, 0, 5);
        entries[e++] = (0xC61D, 4, 1, 65535u, 0);
        entries[e++] = (0xC621, 10, 9, 0, 6);
        entries[e++] = (0xC628, 5, 3, 0, 7);
        entries[e++] = (0xC65A, 3, 1, 23u, 0); // CalibrationIlluminant1 = D50

        int ifdOffset = 8;
        int ifdSize = 2 + (e * 12) + 4;
        int curExt = ifdOffset + ifdSize;
        int bpsLen = spp == 1 ? 0 : 6;
        int camModelLen = UniqueCameraModelAscii.Length;
        const int cm1Len = 9 * 8;
        const int asnLen = 3 * 8;
        int totalLen = curExt + bpsLen + camModelLen + cm1Len + asnLen + stripPayload.Length;

        Span<byte> dst;
        if (allocateArray)
        {
            allocated = GC.AllocateUninitializedArray<byte>(totalLen);
            dst = allocated;
        }
        else
        {
            allocated = null;
            if (destination.Length < totalLen)
            {
                bytesWritten = 0;
                return false;
            }
            dst = destination.Slice(0, totalLen);
        }
        (bigEndian ? "MM\x00\x2A"u8 : "II\x2A\x00"u8).CopyTo(dst[..4]);
        WriteU32(dst.Slice(4, 4), (uint)ifdOffset, bigEndian);
        WriteU16(dst.Slice(8, 2), (ushort)e, bigEndian);

        int pos = 10;
        int extPos = curExt;
        int bpsOff = 0, stripOff = 0, camModelOff = 0, cm1Off = 0, asnOff = 0;
        for (int i = 0; i < e; i++)
        {
            (ushort tag, ushort type, uint count, uint valOrOff, byte kind) = entries[i];
            WriteU16(dst.Slice(pos, 2), tag, bigEndian);
            WriteU16(dst.Slice(pos + 2, 2), type, bigEndian);
            WriteU32(dst.Slice(pos + 4, 4), count, bigEndian);
            Span<byte> valSlot = dst.Slice(pos + 8, 4);
            if (kind == 3)
            {
                valSlot[0] = 0; valSlot[1] = 1; valSlot[2] = 1; valSlot[3] = 2;
            }
            else if (kind == 4)
            {
                valSlot[0] = 1; valSlot[1] = 4; valSlot[2] = 0; valSlot[3] = 0;
            }
            else if (kind == 2)
            {
                WriteU32(valSlot, (uint)extPos, bigEndian);
                bpsOff = extPos;
                extPos += 6;
            }
            else if (kind == 5)
            {
                WriteU32(valSlot, (uint)extPos, bigEndian);
                camModelOff = extPos;
                extPos += camModelLen;
            }
            else if (kind == 6)
            {
                WriteU32(valSlot, (uint)extPos, bigEndian);
                cm1Off = extPos;
                extPos += cm1Len;
            }
            else if (kind == 7)
            {
                WriteU32(valSlot, (uint)extPos, bigEndian);
                asnOff = extPos;
                extPos += asnLen;
            }
            else if (kind == 1)
            {
                WriteU32(valSlot, (uint)extPos, bigEndian);
                stripOff = extPos;
                extPos += stripPayload.Length;
            }
            else if (type == 3 && count == 1)
            {
                WriteU16(valSlot[..2], (ushort)valOrOff, bigEndian);
                valSlot[2] = 0; valSlot[3] = 0;
            }
            else
            {
                WriteU32(valSlot, valOrOff, bigEndian);
            }
            pos += 12;
        }
        WriteU32(dst.Slice(pos, 4), 0, bigEndian); // Next IFD = 0

        if (bpsLen > 0)
        {
            WriteU16(dst.Slice(bpsOff, 2), 16, bigEndian);
            WriteU16(dst.Slice(bpsOff + 2, 2), 16, bigEndian);
            WriteU16(dst.Slice(bpsOff + 4, 2), 16, bigEndian);
        }
        UniqueCameraModelAscii.CopyTo(dst.Slice(camModelOff, camModelLen));
        for (int i = 0; i < 9; i++)
        {
            WriteU32(dst.Slice(cm1Off + (i * 8), 4), unchecked((uint)ColorMatrix1Numerators[i]), bigEndian);
            WriteU32(dst.Slice(cm1Off + (i * 8) + 4, 4), 10_000_000u, bigEndian);
        }
        for (int i = 0; i < 3; i++)
        {
            WriteU32(dst.Slice(asnOff + (i * 8), 4), 1u, bigEndian);
            WriteU32(dst.Slice(asnOff + (i * 8) + 4, 4), 1u, bigEndian);
        }
        stripPayload.CopyTo(dst.Slice(stripOff, stripPayload.Length));
        bytesWritten = totalLen;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteU16(Span<byte> dst, ushort v, bool be)
    {
        if (be) BinaryPrimitives.WriteUInt16BigEndian(dst, v);
        else BinaryPrimitives.WriteUInt16LittleEndian(dst, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteU32(Span<byte> dst, uint v, bool be)
    {
        if (be) BinaryPrimitives.WriteUInt32BigEndian(dst, v);
        else BinaryPrimitives.WriteUInt32LittleEndian(dst, v);
    }
}
