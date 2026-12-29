using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading.Tasks;

namespace Morion.Graphics.Imaging;

public static partial class JpegDecoder
{
    private static void DecodeDeferredIdctStripParallel(
        int rowsInStrip, int baseMcuY, ComponentInfo[] components, short[][] compCoeffs, byte[][] compHasAc,
        int localCompCount, int localMcuCols, int localMaxV, int localWidth, int localHeight,
        byte[]? fusedRgba, bool isFused444, bool isFused422)
    {
        Parallel.For(0, rowsInStrip, stripRow =>
            DecodeDeferredIdctStripRow(
                stripRow, baseMcuY, components, compCoeffs, compHasAc,
                localCompCount, localMcuCols, localMaxV, localWidth, localHeight,
                fusedRgba, isFused444, isFused422));
    }

    private static void DecodeDeferredIdctStripRow(
        int stripRow, int baseMcuY, ComponentInfo[] components, short[][] compCoeffs, byte[][] compHasAc,
        int localCompCount, int localMcuCols, int localMaxV, int localWidth, int localHeight,
        byte[]? fusedRgba, bool isFused444, bool isFused422)
    {
        for (int ci = 0; ci < localCompCount; ci++)
        {
            ComponentInfo c = components[ci];
            short[] blkArr = compCoeffs[ci];
            byte[] acArr = compHasAc[ci];
            byte[] plane = c.Plane!;
            int stride = c.Stride;
            int blksPerRow = localMcuCols * c.H;
            int baseBy = (baseMcuY + stripRow) * c.V;
            int localByBase = stripRow * c.V;

            for (int bv = 0; bv < c.V; bv++)
            {
                int rowOffsetBase = (baseBy + bv) * 8 * stride;
                int blkRowBase = (localByBase + bv) * blksPerRow;
                for (int bx = 0; bx < blksPerRow; bx++)
                {
                    int blkIdx = blkRowBase + bx;
                    if (Avx512F.IsSupported && bx + 1 < blksPerRow && acArr[blkIdx] != 0 && acArr[blkIdx + 1] != 0)
                    {
                        JpegFastDct.InverseDct8x8PairAvx512(
                            blkArr.AsSpan(blkIdx * 64, 128),
                            plane.AsSpan(rowOffsetBase + (bx * 8)),
                            stride);
                        bx++;
                        continue;
                    }
                    DecodeBlockToPlane(
                        blkArr.AsSpan(blkIdx * 64, 64),
                        acArr[blkIdx] != 0,
                        plane,
                        rowOffsetBase + (bx * 8),
                        stride);
                }
            }
        }

        if (fusedRgba is not null)
        {
            int yStart = (baseMcuY + stripRow) * (localMaxV * 8);
            int yEnd = Math.Min(localHeight, yStart + (localMaxV * 8));
            ComponentInfo cY = components[0];
            ComponentInfo cCb = components[1];
            ComponentInfo cCr = components[2];
            if (isFused444)
            {
                for (int y = yStart; y < yEnd; y++)
                    YCbCrColorConverter.Convert444RowToRgba(y, localWidth, cY.Plane!, cY.Stride, cCb.Plane!, cCb.Stride, cCr.Plane!, cCr.Stride, fusedRgba);
            }
            else if (isFused422)
            {
                for (int y = yStart; y < yEnd; y++)
                    YCbCrColorConverter.Convert422RowToRgba(y, localWidth, cY.Plane!, cY.Stride, cCb.Plane!, cCb.Stride, cCr.Plane!, cCr.Stride, fusedRgba);
            }
        }
    }

    private static void DecodeBlockToPlane(ReadOnlySpan<short> coeffs, bool hasAc, byte[] plane, int dstOffset, int stride)
    {
        if (!hasAc)
        {
            int dcVal = ((coeffs[0] + 4) >> 3) + 128;
            byte fill = (byte)(uint)(dcVal < 0 ? 0 : (dcVal > 255 ? 255 : dcVal));
            Span<byte> p = plane;
            for (int row = 0; row < 8; row++)
            {
                p.Slice(dstOffset + (row * stride), 8).Fill(fill);
            }
            return;
        }

        JpegFastDct.InverseDct8x8(coeffs, plane.AsSpan(dstOffset), stride);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int ExpandGrayscaleRowVector128(ReadOnlySpan<byte> srcRow, Span<byte> dstRow, int width)
    {
        if (!BitConverter.IsLittleEndian || !Vector128.IsHardwareAccelerated || width < 4)
            return 0;

        ref byte sRef = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(srcRow);
        ref byte dRef = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(dstRow);
        Vector128<byte> alpha = Vector128.Create(0xFF000000u).AsByte();
        Vector128<byte> shuf = Vector128.Create(
            (byte)0, 0, 0, 0,
            1, 1, 1, 1,
            2, 2, 2, 2,
            3, 3, 3, 3);

        int x = 0;
        int lim = width - 3;
        if (Ssse3.IsSupported)
        {
            for (; x < lim; x += 4)
            {
                uint packed = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, x));
                Vector128<byte> v = Vector128.CreateScalar(packed).AsByte();
                Sse2.Or(Ssse3.Shuffle(v, shuf), alpha).StoreUnsafe(ref Unsafe.Add(ref dRef, x << 2));
            }
            return x;
        }

        for (; x < lim; x += 4)
        {
            uint packed = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, x));
            Vector128<byte> v = Vector128.CreateScalar(packed).AsByte();
            (Vector128.ShuffleNative(v, shuf) | alpha).StoreUnsafe(ref Unsafe.Add(ref dRef, x << 2));
        }
        return x;
    }

    internal static void ExpandGrayscaleRowForTest(ReadOnlySpan<byte> srcRow, Span<byte> dstRow, int width)
    {
        int x = ExpandGrayscaleRowVector128(srcRow, dstRow, width);
        for (; x < width; x++)
        {
            byte lum = srcRow[x];
            int d = x << 2;
            dstRow[d] = lum;
            dstRow[d + 1] = lum;
            dstRow[d + 2] = lum;
            dstRow[d + 3] = 255;
        }
    }

    internal static void DecodeBlockToPlaneForTest(ReadOnlySpan<short> coeffs, bool hasAc, byte[] plane, int dstOffset, int stride) =>
        DecodeBlockToPlane(coeffs, hasAc, plane, dstOffset, stride);
}
