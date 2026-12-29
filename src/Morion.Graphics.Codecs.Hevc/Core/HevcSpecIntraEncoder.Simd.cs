using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Hevc.Core;

internal static partial class HevcSpecIntraEncoder
{
    /// <summary>將 RGBA8 影像快速轉換為對齊填充的 Full-Range BT.601 YCbCr 4:2:0 平面（純整數定點運算，零浮點捨入）。</summary>
    internal static void ConvertRgbaToYCbCr420Fast(
        ReadOnlySpan<byte> rgba, int width, int height, int alignedW, int alignedH,
        ushort[] yPlane, ushort[] cbPlane, ushort[] crPlane)
    {
        int cw = alignedW >> 1;
        int ch = alignedH >> 1;
        ref byte srcBase = ref MemoryMarshal.GetReference(rgba);
        ref ushort yBase = ref MemoryMarshal.GetArrayDataReference(yPlane);
        ref ushort cbBase = ref MemoryMarshal.GetArrayDataReference(cbPlane);
        ref ushort crBase = ref MemoryMarshal.GetArrayDataReference(crPlane);

        bool useSse = Ssse3.IsSupported && Sse41.IsSupported;
        bool useVec128 = !useSse && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian;
        Vector128<byte> shufR = Vector128.Create((byte)0, 4, 8, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
        Vector128<byte> shufG = Vector128.Create((byte)1, 5, 9, 13, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
        Vector128<byte> shufB = Vector128.Create((byte)2, 6, 10, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
        Vector128<int> vY19595 = Vector128.Create(19595);
        Vector128<int> vY38470 = Vector128.Create(38470);
        Vector128<int> vY7471 = Vector128.Create(7471);
        Vector128<int> v32768 = Vector128.Create(32768);
        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> v255 = Vector128.Create(255);

        for (int y = 0; y < height; y++)
        {
            int sRow = y * width * 4;
            int dRow = y * alignedW;
            int x = 0;
            if (useSse)
            {
                for (; x + 4 <= width; x += 4)
                {
                    Vector128<byte> px = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcBase, sRow + (x * 4)));
                    Vector128<int> r = Sse41.ConvertToVector128Int32(Ssse3.Shuffle(px, shufR));
                    Vector128<int> g = Sse41.ConvertToVector128Int32(Ssse3.Shuffle(px, shufG));
                    Vector128<int> b = Sse41.ConvertToVector128Int32(Ssse3.Shuffle(px, shufB));
                    Vector128<int> luma = Sse2.ShiftRightArithmetic(
                        Sse2.Add(Sse2.Add(Sse41.MultiplyLow(r, vY19595), Sse41.MultiplyLow(g, vY38470)), Sse2.Add(Sse41.MultiplyLow(b, vY7471), v32768)), 16);
                    luma = Sse41.Min(v255, Sse41.Max(vZero, luma));
                    Vector128<ushort> packed = Sse41.PackUnsignedSaturate(luma, luma);
                    Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref yBase, dRow + x)), packed.AsUInt64().ToScalar());
                }
            }
            else if (useVec128 && width >= 4)
            {
                x = ConvertRgbaToYCbCr420RowVector128(ref srcBase, sRow, ref yBase, dRow, width);
            }
            for (; x < width; x++)
            {
                int o = sRow + (x * 4);
                int r = Unsafe.Add(ref srcBase, o);
                int g = Unsafe.Add(ref srcBase, o + 1);
                int b = Unsafe.Add(ref srcBase, o + 2);
                int luma = ((19595 * r) + (38470 * g) + (7471 * b) + 32768) >> 16;
                Unsafe.Add(ref yBase, dRow + x) = (ushort)(uint)Math.Clamp(luma, 0, 255);
            }
            ushort edge = Unsafe.Add(ref yBase, dRow + width - 1);
            for (; x < alignedW; x++)
                Unsafe.Add(ref yBase, dRow + x) = edge;
        }
        ReadOnlySpan<ushort> lastY = yPlane.AsSpan((height - 1) * alignedW, alignedW);
        for (int y = height; y < alignedH; y++)
            lastY.CopyTo(yPlane.AsSpan(y * alignedW, alignedW));

        int validCh = (height + 1) >> 1;
        int validCw = (width + 1) >> 1;
        for (int cy = 0; cy < validCh; cy++)
        {
            int sRow = Math.Min(cy * 2, height - 1) * width * 4;
            int cRow = cy * cw;
            for (int cx = 0; cx < validCw; cx++)
            {
                int sx = Math.Min(cx * 2, width - 1);
                int o = sRow + (sx * 4);
                int r = Unsafe.Add(ref srcBase, o);
                int g = Unsafe.Add(ref srcBase, o + 1);
                int b = Unsafe.Add(ref srcBase, o + 2);
                int cb = 128 + (((-11058 * r) - (21710 * g) + (32768 * b) + 32768) >> 16);
                int cr = 128 + (((32768 * r) - (27439 * g) - (5329 * b) + 32768) >> 16);
                Unsafe.Add(ref cbBase, cRow + cx) = (ushort)(uint)Math.Clamp(cb, 0, 255);
                Unsafe.Add(ref crBase, cRow + cx) = (ushort)(uint)Math.Clamp(cr, 0, 255);
            }
            ushort edgeCb = Unsafe.Add(ref cbBase, cRow + validCw - 1);
            ushort edgeCr = Unsafe.Add(ref crBase, cRow + validCw - 1);
            for (int cx = validCw; cx < cw; cx++)
            {
                Unsafe.Add(ref cbBase, cRow + cx) = edgeCb;
                Unsafe.Add(ref crBase, cRow + cx) = edgeCr;
            }
        }
        ReadOnlySpan<ushort> lastCb = cbPlane.AsSpan((validCh - 1) * cw, cw);
        ReadOnlySpan<ushort> lastCr = crPlane.AsSpan((validCh - 1) * cw, cw);
        for (int cy = validCh; cy < ch; cy++)
        {
            lastCb.CopyTo(cbPlane.AsSpan(cy * cw, cw));
            lastCr.CopyTo(crPlane.AsSpan(cy * cw, cw));
        }
    }

    /// <summary>將 RGBA8 影像快速反交錯為 Identity GBR 4:4:4 平面（SSSE3 4 像素/迭代 + 邊界複製填充）。</summary>
    internal static void ConvertRgbaToGbr444Fast(
        ReadOnlySpan<byte> rgba, int width, int height, int alignedW, int alignedH,
        byte[] gPlane, byte[] bPlane, byte[] rPlane)
    {
        ref byte srcBase = ref MemoryMarshal.GetReference(rgba);
        ref byte gBase = ref MemoryMarshal.GetArrayDataReference(gPlane);
        ref byte bBase = ref MemoryMarshal.GetArrayDataReference(bPlane);
        ref byte rBase = ref MemoryMarshal.GetArrayDataReference(rPlane);

        bool useSsse3 = Ssse3.IsSupported;
        bool useVec128 = !useSsse3 && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian;
        Vector128<byte> shufG = Vector128.Create((byte)1, 5, 9, 13, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
        Vector128<byte> shufB = Vector128.Create((byte)2, 6, 10, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
        Vector128<byte> shufR = Vector128.Create((byte)0, 4, 8, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);

        for (int y = 0; y < height; y++)
        {
            int sRow = y * width * 4;
            int dRow = y * alignedW;
            int x = 0;
            if (useSsse3)
            {
                for (; x + 4 <= width; x += 4)
                {
                    Vector128<byte> px = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcBase, sRow + (x * 4)));
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref gBase, dRow + x), Ssse3.Shuffle(px, shufG).AsUInt32().ToScalar());
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, dRow + x), Ssse3.Shuffle(px, shufB).AsUInt32().ToScalar());
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref rBase, dRow + x), Ssse3.Shuffle(px, shufR).AsUInt32().ToScalar());
                }
            }
            else if (useVec128 && width >= 4)
            {
                x = ConvertRgbaToGbr444RowVector128(ref srcBase, sRow, ref gBase, ref bBase, ref rBase, dRow, width);
            }
            for (; x < width; x++)
            {
                int o = sRow + (x * 4);
                Unsafe.Add(ref rBase, dRow + x) = Unsafe.Add(ref srcBase, o);
                Unsafe.Add(ref gBase, dRow + x) = Unsafe.Add(ref srcBase, o + 1);
                Unsafe.Add(ref bBase, dRow + x) = Unsafe.Add(ref srcBase, o + 2);
            }
            byte eg = Unsafe.Add(ref gBase, dRow + width - 1);
            byte eb = Unsafe.Add(ref bBase, dRow + width - 1);
            byte er = Unsafe.Add(ref rBase, dRow + width - 1);
            for (; x < alignedW; x++)
            {
                Unsafe.Add(ref gBase, dRow + x) = eg;
                Unsafe.Add(ref bBase, dRow + x) = eb;
                Unsafe.Add(ref rBase, dRow + x) = er;
            }
        }
        ReadOnlySpan<byte> lastG = gPlane.AsSpan((height - 1) * alignedW, alignedW);
        ReadOnlySpan<byte> lastB = bPlane.AsSpan((height - 1) * alignedW, alignedW);
        ReadOnlySpan<byte> lastR = rPlane.AsSpan((height - 1) * alignedW, alignedW);
        for (int y = height; y < alignedH; y++)
        {
            int dst = y * alignedW;
            lastG.CopyTo(gPlane.AsSpan(dst, alignedW));
            lastB.CopyTo(bPlane.AsSpan(dst, alignedW));
            lastR.CopyTo(rPlane.AsSpan(dst, alignedW));
        }
    }

    /// <summary>SSE2 8×8 16-bit 無號像素絕對差總和（SAD），使用飽和減法聯集避免分支與溢位。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ComputeSad8x8Fast(ushort[] orig, int stride, int x0, int y0, ReadOnlySpan<ushort> pred)
    {
        if (Sse2.IsSupported)
        {
            ref ushort oBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(orig), (y0 * stride) + x0);
            ref ushort pBase = ref MemoryMarshal.GetReference(pred);
            Vector128<ushort> acc = Vector128<ushort>.Zero;
            for (int y = 0; y < 8; y++)
            {
                Vector128<ushort> a = Vector128.LoadUnsafe(ref Unsafe.Add(ref oBase, y * stride));
                Vector128<ushort> b = Vector128.LoadUnsafe(ref Unsafe.Add(ref pBase, y * 8));
                Vector128<ushort> absDiff = Sse2.Or(Sse2.SubtractSaturate(a, b), Sse2.SubtractSaturate(b, a));
                acc = Sse2.Add(acc, absDiff);
            }
            return acc.GetElement(0) + acc.GetElement(1) + acc.GetElement(2) + acc.GetElement(3)
                 + acc.GetElement(4) + acc.GetElement(5) + acc.GetElement(6) + acc.GetElement(7);
        }

        if (!Sse2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            ref ushort oBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(orig), (y0 * stride) + x0);
            ref ushort pBase = ref MemoryMarshal.GetReference(pred);
            Vector128<uint> acc = Vector128<uint>.Zero;
            for (int y = 0; y < 8; y++)
            {
                Vector128<ushort> a = Vector128.LoadUnsafe(ref Unsafe.Add(ref oBase, y * stride));
                Vector128<ushort> b = Vector128.LoadUnsafe(ref Unsafe.Add(ref pBase, y * 8));
                Vector128<ushort> absDiff = Vector128.Max(a, b) - Vector128.Min(a, b);
                acc += Vector128.WidenLower(absDiff) + Vector128.WidenUpper(absDiff);
            }
            return (int)Vector128.Sum(acc);
        }

        int sad = 0;
        for (int y = 0; y < 8; y++)
        {
            int oRow = ((y0 + y) * stride) + x0;
            int pRow = y * 8;
            for (int x = 0; x < 8; x++)
                sad += Math.Abs(orig[oRow + x] - pred[pRow + x]);
        }
        return sad;
    }

    /// <summary>無分支 HEVC Intra 係數死區量化（零配置）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool QuantizeBlockFast(ReadOnlySpan<int> tr, Span<int> qOut, int n, int qScale, int qBits, int add)
    {
        int nzOr = 0;
        long qScaleL = qScale;
        long addL = add;
        for (int i = 0; i < n; i++)
        {
            int c = tr[i];
            int mask = c >> 31;
            int absC = (c ^ mask) - mask;
            int mag = (int)(((absC * qScaleL) + addL) >> qBits);
            int q = (mag ^ mask) - mask;
            if ((uint)(q + 32767) > 65534u)
                q = Math.Clamp(q, -32767, 32767);
            qOut[i] = q;
            nzOr |= q;
        }
        return nzOr != 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ConvertRgbaToYCbCr420RowVector128(
        ref byte srcBase, int sRow, ref ushort yBase, int dRow, int width)
    {
        Vector128<uint> vFF = Vector128.Create(0xFFu);
        Vector128<int> vY19595 = Vector128.Create(19595);
        Vector128<int> vY38470 = Vector128.Create(38470);
        Vector128<int> vY7471 = Vector128.Create(7471);
        Vector128<int> v32768 = Vector128.Create(32768);
        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> v255 = Vector128.Create(255);
        int x = 0;
        for (; x + 4 <= width; x += 4)
        {
            Vector128<uint> px = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcBase, sRow + (x * 4))).AsUInt32();
            Vector128<int> r = (px & vFF).AsInt32();
            Vector128<int> g = ((px >>> 8) & vFF).AsInt32();
            Vector128<int> b = ((px >>> 16) & vFF).AsInt32();
            Vector128<int> luma = Vector128.ShiftRightArithmetic((r * vY19595) + (g * vY38470) + (b * vY7471) + v32768, 16);
            Vector128<int> clamped = Vector128.Min(v255, Vector128.Max(vZero, luma));
            ulong packed = Sse2.IsSupported
                ? Sse2.PackSignedSaturate(clamped, clamped).AsUInt64().ToScalar()
                : Vector128.Narrow(clamped.AsUInt32(), clamped.AsUInt32()).AsUInt64().ToScalar();
            Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref yBase, dRow + x)), packed);
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ConvertRgbaToGbr444RowVector128(
        ref byte srcBase, int sRow, ref byte gBase, ref byte bBase, ref byte rBase, int dRow, int width)
    {
        int x = 0;
        if (!Sse2.IsSupported)
        {
            Vector128<byte> shufG = Vector128.Create((byte)1, 5, 9, 13, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            Vector128<byte> shufB = Vector128.Create((byte)2, 6, 10, 14, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            Vector128<byte> shufR = Vector128.Create((byte)0, 4, 8, 12, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            for (; x + 4 <= width; x += 4)
            {
                Vector128<byte> px = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcBase, sRow + (x * 4)));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref gBase, dRow + x), Vector128.ShuffleNative(px, shufG).AsUInt32().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, dRow + x), Vector128.ShuffleNative(px, shufB).AsUInt32().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref rBase, dRow + x), Vector128.ShuffleNative(px, shufR).AsUInt32().ToScalar());
            }
            return x;
        }

        Vector128<uint> vFF = Vector128.Create(0xFFu);
        for (; x + 4 <= width; x += 4)
        {
            Vector128<uint> px = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcBase, sRow + (x * 4))).AsUInt32();
            Vector128<int> r = (px & vFF).AsInt32();
            Vector128<int> g = ((px >>> 8) & vFF).AsInt32();
            Vector128<int> b = ((px >>> 16) & vFF).AsInt32();
            Vector128<short> r16 = Sse2.PackSignedSaturate(r, r);
            Vector128<short> g16 = Sse2.PackSignedSaturate(g, g);
            Vector128<short> b16 = Sse2.PackSignedSaturate(b, b);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref rBase, dRow + x), Sse2.PackUnsignedSaturate(r16, r16).AsUInt32().ToScalar());
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref gBase, dRow + x), Sse2.PackUnsignedSaturate(g16, g16).AsUInt32().ToScalar());
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bBase, dRow + x), Sse2.PackUnsignedSaturate(b16, b16).AsUInt32().ToScalar());
        }
        return x;
    }
}
