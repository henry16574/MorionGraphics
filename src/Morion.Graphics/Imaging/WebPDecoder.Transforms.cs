using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class WebPDecoder
{
    private static void ApplyInverseColorIndexingInPlace(Span<uint> pixels, int packedW, int height, int origW, int wBits, ReadOnlySpan<uint> palette)
    {
        int palLen = palette.Length;
        ref uint pixRef = ref MemoryMarshal.GetReference(pixels);
        ref uint palRef = ref MemoryMarshal.GetReference(palette);

        if (wBits == 0)
        {
            int count = packedW * height;
            for (int i = 0; i < count; i++)
            {
                uint idx = (Unsafe.Add(ref pixRef, i) >> 8) & 0xFFu;
                Unsafe.Add(ref pixRef, i) = idx < (uint)palLen ? Unsafe.Add(ref palRef, (int)idx) : 0u;
            }
            return;
        }

        // Expanding backwards in-place is safe because packedW <= origW and (x >> wBits) <= x for every pixel.
        int pixelsPerByteMask = (1 << wBits) - 1;
        int bitWidth = 8 >> wBits;
        int mask = (1 << bitWidth) - 1;

        for (int y = height - 1; y >= 0; y--)
        {
            int srcRow = y * packedW;
            int dstRow = y * origW;
            for (int x = origW - 1; x >= 0; x--)
            {
                int byteVal = (int)((Unsafe.Add(ref pixRef, srcRow + (x >> wBits)) >> 8) & 0xFFu);
                int shift = (x & pixelsPerByteMask) * bitWidth;
                uint idx = (uint)((byteVal >> shift) & mask);
                Unsafe.Add(ref pixRef, dstRow + x) = idx < (uint)palLen ? Unsafe.Add(ref palRef, (int)idx) : 0u;
            }
        }
    }

    internal static void ApplyInverseSubtractGreen(Span<uint> pixels)
    {
        int count = pixels.Length;
        if (count == 0) return;

        ref uint pixRef = ref MemoryMarshal.GetReference(pixels);
        int i = 0;

        if (BitConverter.IsLittleEndian && Avx512BW.IsSupported && count >= 16)
        {
            ref byte byteRef = ref Unsafe.As<uint, byte>(ref pixRef);
            Vector512<byte> shufG = Vector512.Create(
                (byte)1, 0x80, 1, 0x80, 5, 0x80, 5, 0x80, 9, 0x80, 9, 0x80, 13, 0x80, 13, 0x80,
                1, 0x80, 1, 0x80, 5, 0x80, 5, 0x80, 9, 0x80, 9, 0x80, 13, 0x80, 13, 0x80,
                1, 0x80, 1, 0x80, 5, 0x80, 5, 0x80, 9, 0x80, 9, 0x80, 13, 0x80, 13, 0x80,
                1, 0x80, 1, 0x80, 5, 0x80, 5, 0x80, 9, 0x80, 9, 0x80, 13, 0x80, 13, 0x80);
            int simdEnd = count - 15;
            for (; i < simdEnd; i += 16)
            {
                ref byte p = ref Unsafe.Add(ref byteRef, i << 2);
                Vector512<byte> v = Vector512.LoadUnsafe(ref p);
                Avx512BW.Add(v, Avx512BW.Shuffle(v, shufG)).StoreUnsafe(ref p);
            }
        }

        if (BitConverter.IsLittleEndian && Avx2.IsSupported && count - i >= 8)
        {
            ref byte byteRef = ref Unsafe.As<uint, byte>(ref pixRef);
            Vector256<byte> shufG = Vector256.Create(
                (byte)1, 0x80, 1, 0x80, 5, 0x80, 5, 0x80, 9, 0x80, 9, 0x80, 13, 0x80, 13, 0x80,
                1, 0x80, 1, 0x80, 5, 0x80, 5, 0x80, 9, 0x80, 9, 0x80, 13, 0x80, 13, 0x80);
            int simdEnd = count - 7;
            for (; i < simdEnd; i += 8)
            {
                ref byte p = ref Unsafe.Add(ref byteRef, i << 2);
                Vector256<byte> v = Vector256.LoadUnsafe(ref p);
                Avx2.Add(v, Avx2.Shuffle(v, shufG)).StoreUnsafe(ref p);
            }
        }
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && count - i >= 4)
        {
            ref byte byteRef = ref Unsafe.As<uint, byte>(ref pixRef);
            Vector128<uint> maskG = Vector128.Create(0x0000FF00u);
            int simdEnd = count - 3;
            for (; i < simdEnd; i += 4)
            {
                ref byte p = ref Unsafe.Add(ref byteRef, i << 2);
                Vector128<uint> v = Vector128.LoadUnsafe(ref p).AsUInt32();
                Vector128<uint> g = v & maskG;
                (v.AsByte() + ((g << 8) | (g >>> 8)).AsByte()).StoreUnsafe(ref p);
            }
        }

        for (; i < count; i++)
        {
            uint p = Unsafe.Add(ref pixRef, i);
            uint g = (p >> 8) & 0xFFu;
            uint r = ((p >> 16) + g) & 0xFFu;
            uint b = (p + g) & 0xFFu;
            Unsafe.Add(ref pixRef, i) = (p & 0xFF00FF00u) | (r << 16) | b;
        }
    }

    internal static void ApplyInverseColorTransform(Span<uint> pixels, int width, int height, int sizeBits, ReadOnlySpan<uint> tData)
    {
        if (pixels.IsEmpty || width <= 0 || height <= 0) return;

        int blockSize = 1 << sizeBits;
        int bw = DivCeilShift(width, sizeBits);
        ref uint pixRef = ref MemoryMarshal.GetReference(pixels);
        ref uint tRef = ref MemoryMarshal.GetReference(tData);
        bool useAvx2 = BitConverter.IsLittleEndian && Avx2.IsSupported;
        bool useVec128 = BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated;
        Vector256<int> maskFF = Vector256.Create(0xFF);
        Vector256<int> maskAG = Vector256.Create(unchecked((int)0xFF00FF00u));

        for (int by = 0, y0 = 0; y0 < height; by++, y0 += blockSize)
        {
            int y1 = Math.Min(y0 + blockSize, height);
            int tRow = by * bw;
            for (int bx = 0, x0 = 0; x0 < width; bx++, x0 += blockSize)
            {
                uint c = Unsafe.Add(ref tRef, tRow + bx);
                int g2r = (sbyte)(c & 0xFFu);
                int g2b = (sbyte)((c >> 8) & 0xFFu);
                int r2b = (sbyte)((c >> 16) & 0xFFu);
                if ((g2r | g2b | r2b) == 0) continue;

                int x1 = Math.Min(x0 + blockSize, width);
                if (BitConverter.IsLittleEndian && Avx512BW.IsSupported && x1 - x0 >= 16)
                {
                    Vector512<int> vG2R = Vector512.Create(g2r);
                    Vector512<int> vG2B = Vector512.Create(g2b);
                    Vector512<int> vR2B = Vector512.Create(r2b);
                    Vector512<int> maskFF512 = Vector512.Create(0xFF);
                    Vector512<int> maskAG512 = Vector512.Create(unchecked((int)0xFF00FF00u));
                    for (int y = y0; y < y1; y++)
                    {
                        ref uint rowRef = ref Unsafe.Add(ref pixRef, y * width);
                        int x = x0;
                        for (; x + 16 <= x1; x += 16)
                        {
                            ref int pPtr = ref Unsafe.As<uint, int>(ref Unsafe.Add(ref rowRef, x));
                            Vector512<int> v = Vector512.LoadUnsafe(ref pPtr);
                            Vector512<int> g = Avx512F.ShiftRightArithmetic(Avx512F.ShiftLeftLogical(v, 16), 24);
                            Vector512<int> dr = Avx512F.ShiftRightArithmetic(Avx512F.MultiplyLow(g, vG2R), 5);
                            Vector512<int> r = Avx512F.And(Avx512F.Add(Avx512F.ShiftRightLogical(v, 16), dr), maskFF512);
                            Vector512<int> rSigned = Avx512F.ShiftRightArithmetic(Avx512F.ShiftLeftLogical(r, 24), 24);
                            Vector512<int> db = Avx512F.Add(
                                Avx512F.ShiftRightArithmetic(Avx512F.MultiplyLow(g, vG2B), 5),
                                Avx512F.ShiftRightArithmetic(Avx512F.MultiplyLow(rSigned, vR2B), 5));
                            Vector512<int> b = Avx512F.And(Avx512F.Add(v, db), maskFF512);
                            Avx512F.Or(Avx512F.Or(Avx512F.And(v, maskAG512), Avx512F.ShiftLeftLogical(r, 16)), b).StoreUnsafe(ref pPtr);
                        }
                        if (useAvx2 && x + 8 <= x1)
                        {
                            Vector256<int> vG2R2 = Vector256.Create(g2r);
                            Vector256<int> vG2B2 = Vector256.Create(g2b);
                            Vector256<int> vR2B2 = Vector256.Create(r2b);
                            for (; x + 8 <= x1; x += 8)
                            {
                                ref int pPtr = ref Unsafe.As<uint, int>(ref Unsafe.Add(ref rowRef, x));
                                Vector256<int> v = Vector256.LoadUnsafe(ref pPtr);
                                Vector256<int> g = Avx2.ShiftRightArithmetic(Avx2.ShiftLeftLogical(v, 16), 24);
                                Vector256<int> dr = Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(g, vG2R2), 5);
                                Vector256<int> r = Avx2.And(Avx2.Add(Avx2.ShiftRightLogical(v, 16), dr), maskFF);
                                Vector256<int> rSigned = Avx2.ShiftRightArithmetic(Avx2.ShiftLeftLogical(r, 24), 24);
                                Vector256<int> db = Avx2.Add(
                                    Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(g, vG2B2), 5),
                                    Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(rSigned, vR2B2), 5));
                                Vector256<int> b = Avx2.And(Avx2.Add(v, db), maskFF);
                                Avx2.Or(Avx2.Or(Avx2.And(v, maskAG), Avx2.ShiftLeftLogical(r, 16)), b).StoreUnsafe(ref pPtr);
                            }
                        }
                        if (useVec128 && x + 4 <= x1)
                        {
                            x = ApplyColorTransformRowVector128(ref rowRef, x, x1, g2r, g2b, r2b);
                        }
                        for (; x < x1; x++)
                        {
                            uint p = Unsafe.Add(ref rowRef, x);
                            int g = (sbyte)(p >> 8);
                            int r = ((int)(p >> 16) + ((g2r * g) >> 5)) & 0xFF;
                            int b = ((int)p + ((g2b * g) >> 5) + ((r2b * (sbyte)r) >> 5)) & 0xFF;
                            Unsafe.Add(ref rowRef, x) = (p & 0xFF00FF00u) | ((uint)r << 16) | (uint)b;
                        }
                    }
                }
                else if (useAvx2 && x1 - x0 >= 8)
                {
                    Vector256<int> vG2R = Vector256.Create(g2r);
                    Vector256<int> vG2B = Vector256.Create(g2b);
                    Vector256<int> vR2B = Vector256.Create(r2b);
                    for (int y = y0; y < y1; y++)
                    {
                        ref uint rowRef = ref Unsafe.Add(ref pixRef, y * width);
                        int x = x0;
                        for (; x + 8 <= x1; x += 8)
                        {
                            ref int pPtr = ref Unsafe.As<uint, int>(ref Unsafe.Add(ref rowRef, x));
                            Vector256<int> v = Vector256.LoadUnsafe(ref pPtr);
                            Vector256<int> g = Avx2.ShiftRightArithmetic(Avx2.ShiftLeftLogical(v, 16), 24);
                            Vector256<int> dr = Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(g, vG2R), 5);
                            Vector256<int> r = Avx2.And(Avx2.Add(Avx2.ShiftRightLogical(v, 16), dr), maskFF);
                            Vector256<int> rSigned = Avx2.ShiftRightArithmetic(Avx2.ShiftLeftLogical(r, 24), 24);
                            Vector256<int> db = Avx2.Add(
                                Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(g, vG2B), 5),
                                Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(rSigned, vR2B), 5));
                            Vector256<int> b = Avx2.And(Avx2.Add(v, db), maskFF);
                            Avx2.Or(Avx2.Or(Avx2.And(v, maskAG), Avx2.ShiftLeftLogical(r, 16)), b).StoreUnsafe(ref pPtr);
                        }
                        if (useVec128 && x + 4 <= x1)
                        {
                            x = ApplyColorTransformRowVector128(ref rowRef, x, x1, g2r, g2b, r2b);
                        }
                        for (; x < x1; x++)
                        {
                            uint p = Unsafe.Add(ref rowRef, x);
                            int g = (sbyte)(p >> 8);
                            int r = ((int)(p >> 16) + ((g2r * g) >> 5)) & 0xFF;
                            int b = ((int)p + ((g2b * g) >> 5) + ((r2b * (sbyte)r) >> 5)) & 0xFF;
                            Unsafe.Add(ref rowRef, x) = (p & 0xFF00FF00u) | ((uint)r << 16) | (uint)b;
                        }
                    }
                }
                else if (useVec128 && x1 - x0 >= 4)
                {
                    ApplyColorTransformBlockVector128(ref pixRef, width, y0, y1, x0, x1, g2r, g2b, r2b);
                }
                else
                {
                    for (int y = y0; y < y1; y++)
                    {
                        ref uint rowRef = ref Unsafe.Add(ref pixRef, y * width);
                        for (int x = x0; x < x1; x++)
                        {
                            uint p = Unsafe.Add(ref rowRef, x);
                            int g = (sbyte)(p >> 8);
                            int r = ((int)(p >> 16) + ((g2r * g) >> 5)) & 0xFF;
                            int b = ((int)p + ((g2b * g) >> 5) + ((r2b * (sbyte)r) >> 5)) & 0xFF;
                            Unsafe.Add(ref rowRef, x) = (p & 0xFF00FF00u) | ((uint)r << 16) | (uint)b;
                        }
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ApplyColorTransformRowVector128(ref uint rowRef, int x, int x1, int g2r, int g2b, int r2b)
    {
        Vector128<int> vG2R = Vector128.Create(g2r);
        Vector128<int> vG2B = Vector128.Create(g2b);
        Vector128<int> vR2B = Vector128.Create(r2b);
        Vector128<int> maskFF = Vector128.Create(0xFF);
        Vector128<int> maskAG = Vector128.Create(unchecked((int)0xFF00FF00u));
        for (; x + 4 <= x1; x += 4)
        {
            ref int pPtr = ref Unsafe.As<uint, int>(ref Unsafe.Add(ref rowRef, x));
            Vector128<int> v = Vector128.LoadUnsafe(ref pPtr);
            Vector128<int> g = (v << 16) >> 24;
            Vector128<int> dr = (g * vG2R) >> 5;
            Vector128<int> r = ((v >>> 16) + dr) & maskFF;
            Vector128<int> rSigned = (r << 24) >> 24;
            Vector128<int> db = ((g * vG2B) >> 5) + ((rSigned * vR2B) >> 5);
            Vector128<int> b = (v + db) & maskFF;
            ((v & maskAG) | (r << 16) | b).StoreUnsafe(ref pPtr);
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ApplyColorTransformBlockVector128(ref uint pixRef, int width, int y0, int y1, int x0, int x1, int g2r, int g2b, int r2b)
    {
        Vector128<int> vG2R = Vector128.Create(g2r);
        Vector128<int> vG2B = Vector128.Create(g2b);
        Vector128<int> vR2B = Vector128.Create(r2b);
        Vector128<int> maskFF = Vector128.Create(0xFF);
        Vector128<int> maskAG = Vector128.Create(unchecked((int)0xFF00FF00u));
        for (int y = y0; y < y1; y++)
        {
            ref uint rowRef = ref Unsafe.Add(ref pixRef, y * width);
            int x = x0;
            for (; x + 4 <= x1; x += 4)
            {
                ref int pPtr = ref Unsafe.As<uint, int>(ref Unsafe.Add(ref rowRef, x));
                Vector128<int> v = Vector128.LoadUnsafe(ref pPtr);
                Vector128<int> g = (v << 16) >> 24;
                Vector128<int> dr = (g * vG2R) >> 5;
                Vector128<int> r = ((v >>> 16) + dr) & maskFF;
                Vector128<int> rSigned = (r << 24) >> 24;
                Vector128<int> db = ((g * vG2B) >> 5) + ((rSigned * vR2B) >> 5);
                Vector128<int> b = (v + db) & maskFF;
                ((v & maskAG) | (r << 16) | b).StoreUnsafe(ref pPtr);
            }
            for (; x < x1; x++)
            {
                uint p = Unsafe.Add(ref rowRef, x);
                int g = (sbyte)(p >> 8);
                int r = ((int)(p >> 16) + ((g2r * g) >> 5)) & 0xFF;
                int b = ((int)p + ((g2b * g) >> 5) + ((r2b * (sbyte)r) >> 5)) & 0xFF;
                Unsafe.Add(ref rowRef, x) = (p & 0xFF00FF00u) | ((uint)r << 16) | (uint)b;
            }
        }
    }

    internal static void ApplyInversePredictorTransform(Span<uint> pixels, int width, int height, int sizeBits, ReadOnlySpan<uint> tData)
    {
        if (pixels.IsEmpty || width <= 0 || height <= 0) return;

        ref uint pixRef = ref MemoryMarshal.GetReference(pixels);
        ref uint tRef = ref MemoryMarshal.GetReference(tData);
        int bw = DivCeilShift(width, sizeBits);

        bool useVec128 = BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated;
        bool useAvx2 = BitConverter.IsLittleEndian && Avx2.IsSupported;
        bool useAvx512 = BitConverter.IsLittleEndian && Avx512BW.IsSupported;
        Vector128<byte> v7F = Vector128.Create((byte)0x7F);
        Vector128<byte> maskFE128 = Vector128.Create((byte)0xFE);
        Vector128<byte> alphaBlack128 = Vector128.Create(0xFF000000u).AsByte();
        Vector512<byte> alphaBlack512 = Vector512.Create(0xFF000000u).AsByte();
        Vector512<byte> maskFE512 = Vector512.Create((byte)0xFE);

        uint first = AddArgb(pixRef, 0xFF000000u);
        pixRef = first;
        int row0X = 1;
        uint row0Left = first;
        if (useVec128 && width >= 5)
        {
            row0X = PrefixSumRow4Vector128(ref pixRef, row0X, width, ref row0Left);
        }
        for (; row0X < width; row0X++)
        {
            row0Left = AddArgb(Unsafe.Add(ref pixRef, row0X), row0Left);
            Unsafe.Add(ref pixRef, row0X) = row0Left;
        }

        Vector256<byte> maskFE = Vector256.Create((byte)0xFE);
        Vector256<byte> alphaBlack = Vector256.Create(0xFF000000u).AsByte();

        for (int y = 1; y < height; y++)
        {
            int row = y * width;
            ref uint curRow = ref Unsafe.Add(ref pixRef, row);
            ref uint topRow = ref Unsafe.Add(ref pixRef, row - width);
            curRow = AddArgb(curRow, topRow);

            int tRow = (y >> sizeBits) * bw;
            for (int bx = 0; bx < bw; bx++)
            {
                int x0 = bx == 0 ? 1 : (bx << sizeBits);
                int x1 = Math.Min((bx + 1) << sizeBits, width);
                if (x0 >= x1) continue;

                int mode = (int)((Unsafe.Add(ref tRef, tRow + bx) >> 8) & 0xFu);
                int x = x0;

                switch (mode)
                {
                    case 0:
                    default:
                        if (useAvx512)
                        {
                            for (; x + 16 <= x1; x += 16)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                Avx512BW.Add(Vector512.LoadUnsafe(ref cPtr), alphaBlack512).StoreUnsafe(ref cPtr);
                            }
                        }
                        if (useAvx2)
                        {
                            for (; x + 8 <= x1; x += 8)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                Avx2.Add(Vector256.LoadUnsafe(ref cPtr), alphaBlack).StoreUnsafe(ref cPtr);
                            }
                        }
                        if (useVec128)
                        {
                            for (; x + 4 <= x1; x += 4)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                (Vector128.LoadUnsafe(ref cPtr) + alphaBlack128).StoreUnsafe(ref cPtr);
                            }
                        }
                        for (; x < x1; x++)
                        {
                            Unsafe.Add(ref curRow, x) = AddArgb(Unsafe.Add(ref curRow, x), 0xFF000000u);
                        }
                        break;

                    case 1:
                    {
                        uint left = Unsafe.Add(ref curRow, x - 1);
                        if (useAvx2 && x + 8 <= x1)
                        {
                            Vector128<byte> leftVec = Vector128.Create(left).AsByte();
                            for (; x + 8 <= x1; x += 8)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                Vector256<byte> v = Vector256.LoadUnsafe(ref cPtr);
                                v = Avx2.Add(v, Avx2.ShiftLeftLogical128BitLane(v, 4));
                                v = Avx2.Add(v, Avx2.ShiftLeftLogical128BitLane(v, 8));
                                Vector128<byte> lo = Sse2.Add(v.GetLower(), leftVec);
                                Vector128<byte> carry = Sse2.Shuffle(lo.AsUInt32(), 0xFF).AsByte();
                                Vector128<byte> hi = Sse2.Add(v.GetUpper(), carry);
                                Vector256.Create(lo, hi).StoreUnsafe(ref cPtr);
                                leftVec = Sse2.Shuffle(hi.AsUInt32(), 0xFF).AsByte();
                            }
                            left = leftVec.AsUInt32().ToScalar();
                        }
                        if (useVec128 && x + 4 <= x1)
                        {
                            x = PrefixSumRow4Vector128(ref curRow, x, x1, ref left);
                        }
                        for (; x < x1; x++)
                        {
                            left = AddArgb(Unsafe.Add(ref curRow, x), left);
                            Unsafe.Add(ref curRow, x) = left;
                        }
                        break;
                    }

                    case 2:
                        if (useAvx512)
                        {
                            for (; x + 16 <= x1; x += 16)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                ref byte tPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x));
                                Avx512BW.Add(Vector512.LoadUnsafe(ref cPtr), Vector512.LoadUnsafe(ref tPtr)).StoreUnsafe(ref cPtr);
                            }
                        }
                        if (useAvx2)
                        {
                            for (; x + 8 <= x1; x += 8)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                ref byte tPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x));
                                Avx2.Add(Vector256.LoadUnsafe(ref cPtr), Vector256.LoadUnsafe(ref tPtr)).StoreUnsafe(ref cPtr);
                            }
                        }
                        if (useVec128)
                        {
                            for (; x + 4 <= x1; x += 4)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                ref byte tPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x));
                                (Vector128.LoadUnsafe(ref cPtr) + Vector128.LoadUnsafe(ref tPtr)).StoreUnsafe(ref cPtr);
                            }
                        }
                        for (; x < x1; x++)
                        {
                            Unsafe.Add(ref curRow, x) = AddArgb(Unsafe.Add(ref curRow, x), Unsafe.Add(ref topRow, x));
                        }
                        break;

                    case 3:
                        if (useAvx512)
                        {
                            for (; x + 16 <= x1; x += 16)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                ref byte trPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x + 1));
                                Avx512BW.Add(Vector512.LoadUnsafe(ref cPtr), Vector512.LoadUnsafe(ref trPtr)).StoreUnsafe(ref cPtr);
                            }
                        }
                        if (useAvx2)
                        {
                            for (; x + 8 <= x1; x += 8)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                ref byte trPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x + 1));
                                Avx2.Add(Vector256.LoadUnsafe(ref cPtr), Vector256.LoadUnsafe(ref trPtr)).StoreUnsafe(ref cPtr);
                            }
                        }
                        if (useVec128)
                        {
                            for (; x + 4 <= x1; x += 4)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                ref byte trPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x + 1));
                                (Vector128.LoadUnsafe(ref cPtr) + Vector128.LoadUnsafe(ref trPtr)).StoreUnsafe(ref cPtr);
                            }
                        }
                        for (; x < x1; x++)
                        {
                            Unsafe.Add(ref curRow, x) = AddArgb(Unsafe.Add(ref curRow, x), Unsafe.Add(ref topRow, x + 1));
                        }
                        break;

                    case 4:
                        if (useAvx512)
                        {
                            for (; x + 16 <= x1; x += 16)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                ref byte tlPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x - 1));
                                Avx512BW.Add(Vector512.LoadUnsafe(ref cPtr), Vector512.LoadUnsafe(ref tlPtr)).StoreUnsafe(ref cPtr);
                            }
                        }
                        if (useAvx2)
                        {
                            for (; x + 8 <= x1; x += 8)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                ref byte tlPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x - 1));
                                Avx2.Add(Vector256.LoadUnsafe(ref cPtr), Vector256.LoadUnsafe(ref tlPtr)).StoreUnsafe(ref cPtr);
                            }
                        }
                        if (useVec128)
                        {
                            for (; x + 4 <= x1; x += 4)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                ref byte tlPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x - 1));
                                (Vector128.LoadUnsafe(ref cPtr) + Vector128.LoadUnsafe(ref tlPtr)).StoreUnsafe(ref cPtr);
                            }
                        }
                        for (; x < x1; x++)
                        {
                            Unsafe.Add(ref curRow, x) = AddArgb(Unsafe.Add(ref curRow, x), Unsafe.Add(ref topRow, x - 1));
                        }
                        break;

                    case 5:
                    {
                        uint left = Unsafe.Add(ref curRow, x - 1);
                        for (; x < x1; x++)
                        {
                            uint pred = Average2(Average2(left, Unsafe.Add(ref topRow, x + 1)), Unsafe.Add(ref topRow, x));
                            left = AddArgb(Unsafe.Add(ref curRow, x), pred);
                            Unsafe.Add(ref curRow, x) = left;
                        }
                        break;
                    }

                    case 6:
                    {
                        uint left = Unsafe.Add(ref curRow, x - 1);
                        for (; x < x1; x++)
                        {
                            left = AddArgb(Unsafe.Add(ref curRow, x), Average2(left, Unsafe.Add(ref topRow, x - 1)));
                            Unsafe.Add(ref curRow, x) = left;
                        }
                        break;
                    }

                    case 7:
                    {
                        if (useVec128)
                        {
                            Vector128<byte> leftV = Vector128.CreateScalar(Unsafe.Add(ref curRow, x - 1)).AsByte();
                            for (; x < x1; x++)
                            {
                                Vector128<byte> topV = Vector128.CreateScalar(Unsafe.Add(ref topRow, x)).AsByte();
                                // Exact VP8L Average2 (round-down): (l & t) + (((l ^ t) >> 1) & 0x7F)
                                Vector128<byte> avg = (leftV & topV) + (((leftV ^ topV).AsUInt16() >>> 1).AsByte() & v7F);
                                leftV = Vector128.CreateScalar(Unsafe.Add(ref curRow, x)).AsByte() + avg;
                                Unsafe.Add(ref curRow, x) = leftV.AsUInt32().ToScalar();
                            }
                        }
                        else
                        {
                            uint left = Unsafe.Add(ref curRow, x - 1);
                            for (; x < x1; x++)
                            {
                                left = AddArgb(Unsafe.Add(ref curRow, x), Average2(left, Unsafe.Add(ref topRow, x)));
                                Unsafe.Add(ref curRow, x) = left;
                            }
                        }
                        break;
                    }

                    case 8:
                        if (useAvx512)
                        {
                            for (; x + 16 <= x1; x += 16)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                Vector512<byte> a = Vector512.LoadUnsafe(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x - 1)));
                                Vector512<byte> b = Vector512.LoadUnsafe(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x)));
                                Vector512<byte> avg = Avx512BW.Add(Avx512F.And(a, b), Avx512F.ShiftRightLogical(Avx512F.And(Avx512F.Xor(a, b), maskFE512).AsUInt32(), 1).AsByte());
                                Avx512BW.Add(Vector512.LoadUnsafe(ref cPtr), avg).StoreUnsafe(ref cPtr);
                            }
                        }
                        if (useAvx2)
                        {
                            for (; x + 8 <= x1; x += 8)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                Vector256<byte> a = Vector256.LoadUnsafe(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x - 1)));
                                Vector256<byte> b = Vector256.LoadUnsafe(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x)));
                                Vector256<byte> avg = Avx2.Add(Avx2.And(a, b), Avx2.ShiftRightLogical(Avx2.And(Avx2.Xor(a, b), maskFE).AsUInt32(), 1).AsByte());
                                Avx2.Add(Vector256.LoadUnsafe(ref cPtr), avg).StoreUnsafe(ref cPtr);
                            }
                        }
                        if (useVec128)
                        {
                            for (; x + 4 <= x1; x += 4)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                Vector128<byte> a = Vector128.LoadUnsafe(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x - 1)));
                                Vector128<byte> b = Vector128.LoadUnsafe(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x)));
                                (Vector128.LoadUnsafe(ref cPtr) + Average2Vec128(a, b, maskFE128)).StoreUnsafe(ref cPtr);
                            }
                        }
                        for (; x < x1; x++)
                        {
                            Unsafe.Add(ref curRow, x) = AddArgb(Unsafe.Add(ref curRow, x), Average2(Unsafe.Add(ref topRow, x - 1), Unsafe.Add(ref topRow, x)));
                        }
                        break;

                    case 9:
                        if (useAvx512)
                        {
                            for (; x + 16 <= x1; x += 16)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                Vector512<byte> a = Vector512.LoadUnsafe(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x)));
                                Vector512<byte> b = Vector512.LoadUnsafe(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x + 1)));
                                Vector512<byte> avg = Avx512BW.Add(Avx512F.And(a, b), Avx512F.ShiftRightLogical(Avx512F.And(Avx512F.Xor(a, b), maskFE512).AsUInt32(), 1).AsByte());
                                Avx512BW.Add(Vector512.LoadUnsafe(ref cPtr), avg).StoreUnsafe(ref cPtr);
                            }
                        }
                        if (useAvx2)
                        {
                            for (; x + 8 <= x1; x += 8)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                Vector256<byte> a = Vector256.LoadUnsafe(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x)));
                                Vector256<byte> b = Vector256.LoadUnsafe(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x + 1)));
                                Vector256<byte> avg = Avx2.Add(Avx2.And(a, b), Avx2.ShiftRightLogical(Avx2.And(Avx2.Xor(a, b), maskFE).AsUInt32(), 1).AsByte());
                                Avx2.Add(Vector256.LoadUnsafe(ref cPtr), avg).StoreUnsafe(ref cPtr);
                            }
                        }
                        if (useVec128)
                        {
                            for (; x + 4 <= x1; x += 4)
                            {
                                ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref curRow, x));
                                Vector128<byte> a = Vector128.LoadUnsafe(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x)));
                                Vector128<byte> b = Vector128.LoadUnsafe(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref topRow, x + 1)));
                                (Vector128.LoadUnsafe(ref cPtr) + Average2Vec128(a, b, maskFE128)).StoreUnsafe(ref cPtr);
                            }
                        }
                        for (; x < x1; x++)
                        {
                            Unsafe.Add(ref curRow, x) = AddArgb(Unsafe.Add(ref curRow, x), Average2(Unsafe.Add(ref topRow, x), Unsafe.Add(ref topRow, x + 1)));
                        }
                        break;

                    case 10:
                    {
                        uint left = Unsafe.Add(ref curRow, x - 1);
                        for (; x < x1; x++)
                        {
                            uint pred = Average2(
                                Average2(left, Unsafe.Add(ref topRow, x - 1)),
                                Average2(Unsafe.Add(ref topRow, x), Unsafe.Add(ref topRow, x + 1)));
                            left = AddArgb(Unsafe.Add(ref curRow, x), pred);
                            Unsafe.Add(ref curRow, x) = left;
                        }
                        break;
                    }

                    case 11:
                    {
                        if (useVec128)
                        {
                            Vector128<byte> leftV = Vector128.CreateScalar(Unsafe.Add(ref curRow, x - 1)).AsByte();
                            Vector128<byte> tlV = Vector128.CreateScalar(Unsafe.Add(ref topRow, x - 1)).AsByte();
                            for (; x < x1; x++)
                            {
                                Vector128<byte> topV = Vector128.CreateScalar(Unsafe.Add(ref topRow, x)).AsByte();
                                int distL = Sad4BytesVec128(topV, tlV);
                                int distT = Sad4BytesVec128(leftV, tlV);
                                Vector128<byte> pred = distL < distT ? leftV : topV;
                                leftV = Vector128.CreateScalar(Unsafe.Add(ref curRow, x)).AsByte() + pred;
                                Unsafe.Add(ref curRow, x) = leftV.AsUInt32().ToScalar();
                                tlV = topV;
                            }
                        }
                        else
                        {
                            uint left = Unsafe.Add(ref curRow, x - 1);
                            for (; x < x1; x++)
                            {
                                uint pred = SelectPredictor(left, Unsafe.Add(ref topRow, x), Unsafe.Add(ref topRow, x - 1));
                                left = AddArgb(Unsafe.Add(ref curRow, x), pred);
                                Unsafe.Add(ref curRow, x) = left;
                            }
                        }
                        break;
                    }

                    case 12:
                    {
                        if (useVec128)
                        {
                            Vector128<byte> leftV = Vector128.CreateScalar(Unsafe.Add(ref curRow, x - 1)).AsByte();
                            Vector128<short> vtl = ZeroExtendLowBytesToInt16(Vector128.CreateScalar(Unsafe.Add(ref topRow, x - 1)).AsByte());
                            for (; x < x1; x++)
                            {
                                Vector128<short> vt = ZeroExtendLowBytesToInt16(Vector128.CreateScalar(Unsafe.Add(ref topRow, x)).AsByte());
                                Vector128<short> vl = ZeroExtendLowBytesToInt16(leftV);
                                Vector128<short> res = (vl + vt) - vtl;
                                Vector128<byte> pred = PackUnsignedSaturateVec128(res);
                                leftV = Vector128.CreateScalar(Unsafe.Add(ref curRow, x)).AsByte() + pred;
                                Unsafe.Add(ref curRow, x) = leftV.AsUInt32().ToScalar();
                                vtl = vt;
                            }
                        }
                        else
                        {
                            uint left = Unsafe.Add(ref curRow, x - 1);
                            for (; x < x1; x++)
                            {
                                uint pred = ClampAddSubtractFull(left, Unsafe.Add(ref topRow, x), Unsafe.Add(ref topRow, x - 1));
                                left = AddArgb(Unsafe.Add(ref curRow, x), pred);
                                Unsafe.Add(ref curRow, x) = left;
                            }
                        }
                        break;
                    }

                    case 13:
                    {
                        if (useVec128)
                        {
                            Vector128<byte> leftV = Vector128.CreateScalar(Unsafe.Add(ref curRow, x - 1)).AsByte();
                            Vector128<short> vtl = ZeroExtendLowBytesToInt16(Vector128.CreateScalar(Unsafe.Add(ref topRow, x - 1)).AsByte());
                            for (; x < x1; x++)
                            {
                                Vector128<byte> topV = Vector128.CreateScalar(Unsafe.Add(ref topRow, x)).AsByte();
                                Vector128<byte> avg = (leftV & topV) + (((leftV ^ topV).AsUInt16() >>> 1).AsByte() & v7F);
                                Vector128<short> va = ZeroExtendLowBytesToInt16(avg);
                                Vector128<short> diff = va - vtl;
                                Vector128<short> half = (diff - (diff >> 15)) >> 1;
                                Vector128<byte> pred = PackUnsignedSaturateVec128(va + half);
                                leftV = Vector128.CreateScalar(Unsafe.Add(ref curRow, x)).AsByte() + pred;
                                Unsafe.Add(ref curRow, x) = leftV.AsUInt32().ToScalar();
                                vtl = ZeroExtendLowBytesToInt16(topV);
                            }
                        }
                        else
                        {
                            uint left = Unsafe.Add(ref curRow, x - 1);
                            for (; x < x1; x++)
                            {
                                uint pred = ClampAddSubtractHalf(Average2(left, Unsafe.Add(ref topRow, x)), Unsafe.Add(ref topRow, x - 1));
                                left = AddArgb(Unsafe.Add(ref curRow, x), pred);
                                Unsafe.Add(ref curRow, x) = left;
                            }
                        }
                        break;
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PrefixSumRow4Vector128(ref uint rowRef, int x, int x1, ref uint left)
    {
        Vector128<byte> leftVec = Vector128.Create(left).AsByte();
        for (; x + 4 <= x1; x += 4)
        {
            ref byte cPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref rowRef, x));
            Vector128<byte> v = Vector128.LoadUnsafe(ref cPtr);
            if (Sse2.IsSupported)
            {
                v = Sse2.Add(v, Sse2.ShiftLeftLogical128BitLane(v, 4));
                v = Sse2.Add(v, Sse2.ShiftLeftLogical128BitLane(v, 8));
                v = Sse2.Add(v, leftVec);
                v.StoreUnsafe(ref cPtr);
                leftVec = Sse2.Shuffle(v.AsUInt32(), 0xFF).AsByte();
            }
            else
            {
                Vector128<uint> u0 = v.AsUInt32();
                v += Vector128.Create(0u, u0.GetElement(0), u0.GetElement(1), u0.GetElement(2)).AsByte();
                Vector128<ulong> u1 = v.AsUInt64();
                v += Vector128.Create(0UL, u1.GetElement(0)).AsByte();
                v += leftVec;
                v.StoreUnsafe(ref cPtr);
                leftVec = Vector128.Create(v.AsUInt32().GetElement(3)).AsByte();
            }
        }
        left = leftVec.AsUInt32().ToScalar();
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Average2Vec128(Vector128<byte> a, Vector128<byte> b, Vector128<byte> maskFE) =>
        (a & b) + (((a ^ b) & maskFE).AsUInt32() >>> 1).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> ZeroExtendLowBytesToInt16(Vector128<byte> v) =>
        Sse2.IsSupported
            ? Sse2.UnpackLow(v, Vector128<byte>.Zero).AsInt16()
            : Vector128.WidenLower(v).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> PackUnsignedSaturateVec128(Vector128<short> v)
    {
        if (Sse2.IsSupported)
            return Sse2.PackUnsignedSaturate(v, v);
        Vector128<ushort> clamped = Vector128.Min(Vector128.Max(v, Vector128<short>.Zero).AsUInt16(), Vector128.Create((ushort)255));
        return Vector128.Narrow(clamped, clamped);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sad4BytesVec128(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported)
            return Sse2.SumAbsoluteDifferences(a, b).ToScalar();
        Vector128<byte> absDiff = Vector128.Max(a, b) - Vector128.Min(a, b);
        return Vector128.Sum(Vector128.WidenLower(absDiff));
    }
}
