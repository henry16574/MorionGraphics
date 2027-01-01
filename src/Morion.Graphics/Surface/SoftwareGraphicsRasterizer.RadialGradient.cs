using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Surface;

internal static partial class SoftwareGraphicsRasterizer
{
    private const int RadialParallelMinPixels = 12288;
    private const int RadialMinRowsPerChunk = 16;

    public static void FillRadialGradient(byte[] buffer, int w, int h, RectF bounds, float radius, PointF centerNorm, float radiusNorm, ReadOnlySpan<GradientStop> stops, float opacity, RectF clip)
    {
        if (stops.IsEmpty || bounds.IsEmpty || opacity <= 0.001f) return;

        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.X, bounds.X)));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Y, bounds.Y)));
        int x1 = Math.Min(w, (int)MathF.Ceiling(MathF.Min(clip.Right, bounds.Right)));
        int y1 = Math.Min(h, (int)MathF.Ceiling(MathF.Min(clip.Bottom, bounds.Bottom)));
        if (x1 <= x0 || y1 <= y0) return;

        Color[] lut = ArrayPool<Color>.Shared.Rent(256);
        uint[] packed = ArrayPool<uint>.Shared.Rent(256);
        try
        {
            BakeGradientLut(stops, opacity, lut.AsSpan(0, 256));
            uint alphaAnd = 0xFF00_0000u;
            for (int i = 0; i < 256; i++)
            {
                Color c = lut[i];
                uint p = c.R | ((uint)c.G << 8) | ((uint)c.B << 16) | ((uint)c.A << 24);
                packed[i] = p;
                alphaAnd &= p;
            }
            bool allOpaqueLut = alphaAnd == 0xFF00_0000u;

            float r = Math.Clamp(radius, 0f, MathF.Min(bounds.Width, bounds.Height) * 0.5f);
            var ctx = new RadialFillContext(
                buffer, w, lut, packed,
                bounds.Width * 0.5f, bounds.Height * 0.5f,
                bounds.MidX, bounds.MidY, r,
                bounds.X + (bounds.Width * centerNorm.X),
                bounds.Y + (bounds.Height * centerNorm.Y),
                255f / MathF.Max(1f, MathF.Max(bounds.Width, bounds.Height) * radiusNorm),
                x0, x1, allOpaqueLut);

            int rows = y1 - y0;
            long area = (long)(x1 - x0) * rows;
            if (MorionExecutionOptions.EnableIntraImageMultiThreading &&
                area >= RadialParallelMinPixels && rows >= RadialMinRowsPerChunk * 2 && Environment.ProcessorCount > 1)
            {
                FillRadialGradientParallel(in ctx, y0, y1, rows);
            }
            else
            {
                ctx.RenderRows(y0, y1);
            }
        }
        finally
        {
            ArrayPool<Color>.Shared.Return(lut);
            ArrayPool<uint>.Shared.Return(packed);
        }
    }

    private static void FillRadialGradientParallel(in RadialFillContext ctx, int y0, int y1, int rows)
    {
        RadialFillContext localCtx = ctx;
        int chunks = Math.Min(Environment.ProcessorCount, rows / RadialMinRowsPerChunk);
        int per = (rows + chunks - 1) / chunks;
        Parallel.For(0, chunks, ci =>
        {
            int ys = y0 + (ci * per);
            int ye = Math.Min(y1, ys + per);
            if (ys < ye) localCtx.RenderRows(ys, ye);
        });
    }

    private static Vector128<byte> RadialAlphaShufMask128 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(
        (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15); }

    internal static void BlendRadialInteriorSpanForTest(
        byte[] buffer, uint[] packed, Color[] lut, int rowByte, int pxStart, int pxEnd,
        float ry2, float gradCx, float invGradR255, bool allOpaqueLut)
    {
        if (pxEnd <= pxStart)
            return;

        if (packed.Length < 256 || lut.Length < 256)
            throw new ArgumentOutOfRangeException(nameof(lut), "LUT must contain at least 256 entries.");

        if (rowByte < 0 || pxStart < 0 || (long)rowByte + ((long)pxEnd << 2) > buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(pxEnd), "Destination buffer is too small for radial span.");

        var ctx = new RadialFillContext(
            buffer, 0, lut, packed, 0f, 0f, 0f, 0f, 0f, gradCx, 0f, invGradR255, pxStart, pxEnd, allOpaqueLut);
        ctx.BlendInteriorSpan(rowByte, pxStart, pxEnd, ry2);
    }

    internal static void BlendRadialInteriorSpanVector128ForTest(
        byte[] buffer, uint[] packed, Color[] lut, int rowByte, int pxStart, int pxEnd,
        float ry2, float gradCx, float invGradR255, bool allOpaqueLut)
    {
        if (pxEnd <= pxStart)
            return;

        if (packed.Length < 256 || lut.Length < 256)
            throw new ArgumentOutOfRangeException(nameof(lut), "LUT must contain at least 256 entries.");

        if (rowByte < 0 || pxStart < 0 || (long)rowByte + ((long)pxEnd << 2) > buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(pxEnd), "Destination buffer is too small for radial span.");

        int px = pxStart;
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && pxEnd - px >= 4)
        {
            px = BlendRadialInteriorSpanVector128(buffer, packed, lut, rowByte, px, pxEnd, ry2, gradCx, invGradR255, allOpaqueLut);
        }

        ref byte bufRef = ref MemoryMarshal.GetArrayDataReference(buffer);
        ref uint lutRef = ref MemoryMarshal.GetArrayDataReference(packed);
        if (allOpaqueLut)
        {
            ref uint dstU = ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref bufRef, rowByte + (px << 2)));
            int end = pxEnd - px;
            for (int k = 0; k < end; k++)
            {
                float rx = (px + k + 0.5f) - gradCx;
                int li = Math.Clamp((int)((MathF.Sqrt((rx * rx) + ry2) * invGradR255) + 0.5f), 0, 255);
                Unsafe.Add(ref dstU, k) = Unsafe.Add(ref lutRef, li);
            }
            return;
        }

        for (; px < pxEnd; px++)
        {
            float rx = (px + 0.5f) - gradCx;
            int li = Math.Clamp((int)((MathF.Sqrt((rx * rx) + ry2) * invGradR255) + 0.5f), 0, 255);
            BlendRadialPixelInline(buffer, rowByte + (px * 4), lut[li]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int BlendRadialInteriorSpanVector128(
        byte[] buffer, uint[] packed, Color[] lut, int rowByte, int px, int pxEnd,
        float ry2, float gradCx, float invGradR255, bool allOpaqueLut)
    {
        if (!float.IsFinite(ry2) || ry2 < 0f || !float.IsFinite(gradCx) || !float.IsFinite(invGradR255) || invGradR255 == 0f)
            return px;

        ref byte bufRef = ref MemoryMarshal.GetArrayDataReference(buffer);
        ref uint lutRef = ref MemoryMarshal.GetArrayDataReference(packed);
        Vector128<float> vRy2 = Vector128.Create(ry2);
        Vector128<float> vScale = Vector128.Create(invGradR255);
        Vector128<float> vHalf = Vector128.Create(0.5f);
        Vector128<float> vZero = Vector128<float>.Zero;
        Vector128<float> v255 = Vector128.Create(255f);
        Vector128<float> vStep = Vector128.Create(4f);
        Vector128<float> vRx = Vector128.Create((px + 0.5f) - gradCx) + Vector128.Create(0f, 1f, 2f, 3f);
        Vector128<uint> alphaMask = Vector128.Create(0xFF000000u);

        if (allOpaqueLut)
        {
            for (; px + 4 <= pxEnd; px += 4, vRx += vStep)
            {
                Vector128<float> dist = Vector128.Sqrt(Vector128.MultiplyAddEstimate(vRx, vRx, vRy2));
                Vector128<float> scaled = Vector128.MultiplyAddEstimate(dist, vScale, vHalf);
                Vector128<int> vi = Vector128.ConvertToInt32(Vector128.MinNative(Vector128.MaxNative(scaled, vZero), v255));
                Vector128<uint> outPx = Vector128.Create(
                    Unsafe.Add(ref lutRef, vi.GetElement(0)),
                    Unsafe.Add(ref lutRef, vi.GetElement(1)),
                    Unsafe.Add(ref lutRef, vi.GetElement(2)),
                    Unsafe.Add(ref lutRef, vi.GetElement(3)));
                outPx.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref bufRef, rowByte + (px << 2))));
            }
            return px;
        }

        Vector128<byte> alphaShuf = RadialAlphaShufMask128;
        Vector128<ushort> v255w = Vector128.Create((ushort)255);
        Vector128<ushort> v128w = Vector128.Create((ushort)128);
        Vector128<byte> zero = Vector128<byte>.Zero;

        for (; px + 4 <= pxEnd; px += 4, vRx += vStep)
        {
            Vector128<float> dist = Vector128.Sqrt(Vector128.MultiplyAddEstimate(vRx, vRx, vRy2));
            Vector128<float> scaled = Vector128.MultiplyAddEstimate(dist, vScale, vHalf);
            Vector128<int> vi = Vector128.ConvertToInt32(Vector128.MinNative(Vector128.MaxNative(scaled, vZero), v255));
            int i0 = vi.GetElement(0);
            int i1 = vi.GetElement(1);
            int i2 = vi.GetElement(2);
            int i3 = vi.GetElement(3);

            ref byte dstByte = ref Unsafe.Add(ref bufRef, rowByte + (px << 2));
            Vector128<uint> dst = Vector128.LoadUnsafe(ref Unsafe.As<byte, uint>(ref dstByte));
            if (!Vector128.EqualsAll(dst & alphaMask, alphaMask))
            {
                int di = rowByte + (px << 2);
                BlendRadialPixelInline(buffer, di, lut[i0]);
                BlendRadialPixelInline(buffer, di + 4, lut[i1]);
                BlendRadialPixelInline(buffer, di + 8, lut[i2]);
                BlendRadialPixelInline(buffer, di + 12, lut[i3]);
                continue;
            }

            Vector128<byte> s8 = Vector128.Create(
                Unsafe.Add(ref lutRef, i0), Unsafe.Add(ref lutRef, i1),
                Unsafe.Add(ref lutRef, i2), Unsafe.Add(ref lutRef, i3)).AsByte();
            Vector128<byte> d8 = dst.AsByte();
            Vector128<uint> outPx;

            if (Sse2.IsSupported && Ssse3.IsSupported)
            {
                Vector128<byte> a8 = Ssse3.Shuffle(s8, alphaShuf);
                Vector128<ushort> saLo = Sse2.UnpackLow(a8, zero).AsUInt16();
                Vector128<ushort> saHi = Sse2.UnpackHigh(a8, zero).AsUInt16();
                Vector128<ushort> invLo = Sse2.Subtract(v255w, saLo);
                Vector128<ushort> invHi = Sse2.Subtract(v255w, saHi);

                Vector128<ushort> rrLo = Sse2.Add(
                    Sse2.Add(
                        Sse2.MultiplyLow(Sse2.UnpackLow(s8, zero).AsUInt16(), saLo),
                        Sse2.MultiplyLow(Sse2.UnpackLow(d8, zero).AsUInt16(), invLo)),
                    v128w);
                Vector128<ushort> rrHi = Sse2.Add(
                    Sse2.Add(
                        Sse2.MultiplyLow(Sse2.UnpackHigh(s8, zero).AsUInt16(), saHi),
                        Sse2.MultiplyLow(Sse2.UnpackHigh(d8, zero).AsUInt16(), invHi)),
                    v128w);

                Vector128<ushort> resLo = Sse2.ShiftRightLogical(Sse2.Add(rrLo, Sse2.ShiftRightLogical(rrLo, 8)), 8);
                Vector128<ushort> resHi = Sse2.ShiftRightLogical(Sse2.Add(rrHi, Sse2.ShiftRightLogical(rrHi, 8)), 8);
                outPx = Sse2.PackUnsignedSaturate(resLo.AsInt16(), resHi.AsInt16()).AsUInt32() | alphaMask;
            }
            else
            {
                Vector128<byte> a8 = Vector128.ShuffleNative(s8, alphaShuf);
                Vector128<ushort> saLo = Vector128.WidenLower(a8);
                Vector128<ushort> saHi = Vector128.WidenUpper(a8);
                Vector128<ushort> rrLo = (Vector128.WidenLower(s8) * saLo) + (Vector128.WidenLower(d8) * (v255w - saLo)) + v128w;
                Vector128<ushort> rrHi = (Vector128.WidenUpper(s8) * saHi) + (Vector128.WidenUpper(d8) * (v255w - saHi)) + v128w;
                Vector128<ushort> resLo = Vector128.ShiftRightLogical(rrLo + Vector128.ShiftRightLogical(rrLo, 8), 8);
                Vector128<ushort> resHi = Vector128.ShiftRightLogical(rrHi + Vector128.ShiftRightLogical(rrHi, 8), 8);
                outPx = Vector128.Narrow(resLo, resHi).AsUInt32() | alphaMask;
            }

            outPx.StoreUnsafe(ref Unsafe.As<byte, uint>(ref dstByte));
        }

        return px;
    }

    private readonly struct RadialFillContext(
        byte[] buffer,
        int width,
        Color[] lut,
        uint[] packed,
        float halfW,
        float halfH,
        float cx,
        float cy,
        float radius,
        float gradCx,
        float gradCy,
        float invGradR255,
        int x0,
        int x1,
        bool allOpaqueLut)
    {
        private readonly byte[] Buffer = buffer;
        private readonly int Width = width;
        private readonly Color[] Lut = lut;
        private readonly uint[] Packed = packed;
        private readonly float HalfW = halfW, HalfH = halfH, Cx = cx, Cy = cy, Radius = radius;
        private readonly float GradCx = gradCx, GradCy = gradCy, InvGradR255 = invGradR255;
        private readonly int X0 = x0, X1 = x1;
        private readonly bool AllOpaqueLut = allOpaqueLut;

        public void RenderRows(int yStart, int yEnd)
        {
            for (int py = yStart; py < yEnd; py++) RenderRow(py);
        }

        private void RenderRow(int py)
        {
            float dy = (py + 0.5f) - Cy;
            float dyCorner = MathF.Abs(dy) - (HalfH - Radius);
            if (dyCorner > Radius + 0.5f) return;

            float chord = dyCorner <= 0f ? HalfW : (HalfW - Radius) + MathF.Sqrt(MathF.Max(0f, (Radius * Radius) - (dyCorner * dyCorner)));
            int rowX0 = Math.Max(X0, (int)MathF.Floor(Cx - chord - 1f));
            int rowX1 = Math.Min(X1, (int)MathF.Ceiling(Cx + chord + 1f));
            if (rowX1 <= rowX0) return;

            float ry = (py + 0.5f) - GradCy;
            float ry2 = ry * ry;
            int rowByte = py * Width * 4;

            if (MathF.Abs(dy) <= HalfH - 0.5f)
            {
                int inX0 = Math.Clamp((int)MathF.Ceiling(Cx - chord + 0.5f), rowX0, rowX1);
                int inX1 = Math.Clamp((int)MathF.Floor(Cx + chord - 0.5f), inX0, rowX1);
                BlendEdgePixels(rowByte, rowX0, inX0, dy, ry2);
                BlendInteriorSpan(rowByte, inX0, inX1, ry2);
                BlendEdgePixels(rowByte, inX1, rowX1, dy, ry2);
                return;
            }

            BlendEdgePixels(rowByte, rowX0, rowX1, dy, ry2);
        }

        private void BlendEdgePixels(int rowByte, int pxStart, int pxEnd, float dy, float ry2)
        {
            for (int px = pxStart; px < pxEnd; px++)
            {
                float rx = (px + 0.5f) - GradCx;
                float d = SdfRoundRect((px + 0.5f) - Cx, dy, HalfW, HalfH, Radius);
                float cov = Math.Clamp(0.5f - d, 0f, 1f);
                if (cov <= 0f) continue;
                int li = Math.Clamp((int)(MathF.Sqrt((rx * rx) + ry2) * InvGradR255 + 0.5f), 0, 255);
                Color c = Lut[li].ScaleAlpha(cov);
                if (c.A > 0) BlendPixel(Buffer, rowByte + (px * 4), c);
            }
        }

        internal void BlendInteriorSpan(int rowByte, int pxStart, int pxEnd, float ry2)
        {
            int px = pxStart;
            ref byte bufRef = ref MemoryMarshal.GetArrayDataReference(Buffer);
            ref uint lutRef = ref MemoryMarshal.GetArrayDataReference(Packed);

            if (BitConverter.IsLittleEndian && Avx512F.IsSupported && pxEnd - px >= 16)
            {
                Vector512<float> vRy2 = Vector512.Create(ry2);
                Vector512<float> vScale = Vector512.Create(InvGradR255);
                Vector512<float> vHalf = Vector512.Create(0.5f);
                Vector512<float> vZero = Vector512<float>.Zero;
                Vector512<float> v255 = Vector512.Create(255f);
                Vector512<float> vStep = Vector512.Create(16f);
                Vector512<float> vRx = Vector512.Create((px + 0.5f) - GradCx) +
                    Vector512.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f, 9f, 10f, 11f, 12f, 13f, 14f, 15f);
                Vector512<uint> alphaMask512 = Vector512.Create(0xFF000000u);
                Span<int> idx16 = stackalloc int[16];

                if (AllOpaqueLut)
                {
                    for (; px + 16 <= pxEnd; px += 16, vRx += vStep)
                    {
                        Vector512<float> dist = Avx512F.Sqrt(Avx512F.FusedMultiplyAdd(vRx, vRx, vRy2));
                        Vector512<float> scaled = Avx512F.FusedMultiplyAdd(dist, vScale, vHalf);
                        Vector512<int> vi = Avx512F.ConvertToVector512Int32WithTruncation(
                            Avx512F.Min(Avx512F.Max(scaled, vZero), v255));
                        vi.CopyTo(idx16);

                        ref uint dstU = ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref bufRef, rowByte + (px << 2)));
                        for (int k = 0; k < 16; k++)
                        {
                            Unsafe.Add(ref dstU, k) = Unsafe.Add(ref lutRef, idx16[k]);
                        }
                    }
                }
                else if (Avx512BW.IsSupported)
                {
                    Vector512<byte> alphaShuf512 = Vector512.Create(
                        Vector256.Create(
                            (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
                            3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15),
                        Vector256.Create(
                            (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
                            3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15));
                    Vector512<short> v255w = Vector512.Create((short)255);
                    Vector512<short> v128w = Vector512.Create((short)128);
                    Vector512<byte> zero512 = Vector512<byte>.Zero;
                    Span<uint> srcTmp = stackalloc uint[16];

                    for (; px + 16 <= pxEnd; px += 16, vRx += vStep)
                    {
                        Vector512<float> dist = Avx512F.Sqrt(Avx512F.FusedMultiplyAdd(vRx, vRx, vRy2));
                        Vector512<float> scaled = Avx512F.FusedMultiplyAdd(dist, vScale, vHalf);
                        Vector512<int> vi = Avx512F.ConvertToVector512Int32WithTruncation(
                            Avx512F.Min(Avx512F.Max(scaled, vZero), v255));
                        vi.CopyTo(idx16);

                        ref byte dstByte = ref Unsafe.Add(ref bufRef, rowByte + (px << 2));
                        Vector512<uint> dst = Vector512.LoadUnsafe(ref Unsafe.As<byte, uint>(ref dstByte));
                        if (!Vector512.EqualsAll(dst & alphaMask512, alphaMask512))
                        {
                            int di = rowByte + (px << 2);
                            for (int k = 0; k < 16; k++, di += 4) BlendRadialPixelInline(Buffer, di, Lut[idx16[k]]);
                            continue;
                        }

                        for (int k = 0; k < 16; k++)
                            srcTmp[k] = Unsafe.Add(ref lutRef, idx16[k]);
                        Vector512<byte> s8 = Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(srcTmp)).AsByte();
                        Vector512<byte> d8 = dst.AsByte();
                        Vector512<byte> a8 = Avx512BW.Shuffle(s8, alphaShuf512);

                        Vector512<short> saLo = Avx512BW.UnpackLow(a8, zero512).AsInt16();
                        Vector512<short> saHi = Avx512BW.UnpackHigh(a8, zero512).AsInt16();
                        Vector512<short> invLo = Avx512BW.Subtract(v255w, saLo);
                        Vector512<short> invHi = Avx512BW.Subtract(v255w, saHi);

                        Vector512<short> rrLo = Avx512BW.Add(
                            Avx512BW.Add(
                                Avx512BW.MultiplyLow(Avx512BW.UnpackLow(s8, zero512).AsInt16(), saLo),
                                Avx512BW.MultiplyLow(Avx512BW.UnpackLow(d8, zero512).AsInt16(), invLo)),
                            v128w);
                        Vector512<short> rrHi = Avx512BW.Add(
                            Avx512BW.Add(
                                Avx512BW.MultiplyLow(Avx512BW.UnpackHigh(s8, zero512).AsInt16(), saHi),
                                Avx512BW.MultiplyLow(Avx512BW.UnpackHigh(d8, zero512).AsInt16(), invHi)),
                            v128w);

                        Vector512<short> resLo = Avx512BW.ShiftRightLogical(Avx512BW.Add(rrLo, Avx512BW.ShiftRightLogical(rrLo, 8)), 8);
                        Vector512<short> resHi = Avx512BW.ShiftRightLogical(Avx512BW.Add(rrHi, Avx512BW.ShiftRightLogical(rrHi, 8)), 8);

                        Vector512<uint> outPx = Avx512BW.PackUnsignedSaturate(resLo, resHi).AsUInt32() | alphaMask512;
                        outPx.StoreUnsafe(ref Unsafe.As<byte, uint>(ref dstByte));
                    }
                }
            }

            if (BitConverter.IsLittleEndian && Avx2.IsSupported && pxEnd - px >= 8)
            {
                Vector256<float> vRy2 = Vector256.Create(ry2);
                Vector256<float> vScale = Vector256.Create(InvGradR255);
                Vector256<float> vHalf = Vector256.Create(0.5f);
                Vector256<float> vZero = Vector256<float>.Zero;
                Vector256<float> v255 = Vector256.Create(255f);
                Vector256<float> vStep = Vector256.Create(8f);
                Vector256<float> vRx = Vector256.Create((px + 0.5f) - GradCx) + Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f);
                Vector256<byte> alphaShuf = Vector256.Create(
                    (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
                    3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
                Vector256<short> v255w = Vector256.Create((short)255);
                Vector256<short> v128 = Vector256.Create((short)128);
                Vector256<byte> zero = Vector256<byte>.Zero;
                Vector256<uint> alphaMask = Vector256.Create(0xFF000000u);
                Span<int> idx = stackalloc int[8];

                for (; px + 8 <= pxEnd; px += 8, vRx += vStep)
                {
                    Vector256<float> dist = Avx.Sqrt((vRx * vRx) + vRy2);
                    Vector256<float> scaled = (dist * vScale) + vHalf;
                    Vector256<int> vi = Avx.ConvertToVector256Int32WithTruncation(Avx.Min(Avx.Max(scaled, vZero), v255));
                    vi.CopyTo(idx);

                    ref byte dstByte = ref Unsafe.Add(ref bufRef, rowByte + (px * 4));
                    if (AllOpaqueLut)
                    {
                        ref uint dstU = ref Unsafe.As<byte, uint>(ref dstByte);
                        for (int k = 0; k < 8; k++)
                            Unsafe.Add(ref dstU, k) = Unsafe.Add(ref lutRef, idx[k]);
                        continue;
                    }

                    Vector256<uint> dst = Vector256.LoadUnsafe(ref Unsafe.As<byte, uint>(ref dstByte));
                    if (!Vector256.EqualsAll(dst & alphaMask, alphaMask))
                    {
                        int di = rowByte + (px * 4);
                        for (int k = 0; k < 8; k++, di += 4) BlendRadialPixelInline(Buffer, di, Lut[idx[k]]);
                        continue;
                    }

                    Vector256<uint> src = Vector256.Create(
                        Unsafe.Add(ref lutRef, idx[0]), Unsafe.Add(ref lutRef, idx[1]),
                        Unsafe.Add(ref lutRef, idx[2]), Unsafe.Add(ref lutRef, idx[3]),
                        Unsafe.Add(ref lutRef, idx[4]), Unsafe.Add(ref lutRef, idx[5]),
                        Unsafe.Add(ref lutRef, idx[6]), Unsafe.Add(ref lutRef, idx[7]));

                    Vector256<byte> s8 = src.AsByte();
                    Vector256<byte> d8 = dst.AsByte();
                    Vector256<byte> a8 = Avx2.Shuffle(s8, alphaShuf);

                    Vector256<short> saLo = Avx2.UnpackLow(a8, zero).AsInt16();
                    Vector256<short> saHi = Avx2.UnpackHigh(a8, zero).AsInt16();
                    Vector256<short> invLo = Avx2.Subtract(v255w, saLo);
                    Vector256<short> invHi = Avx2.Subtract(v255w, saHi);

                    Vector256<short> rrLo = Avx2.Add(
                        Avx2.Add(
                            Avx2.MultiplyLow(Avx2.UnpackLow(s8, zero).AsInt16(), saLo),
                            Avx2.MultiplyLow(Avx2.UnpackLow(d8, zero).AsInt16(), invLo)),
                        v128);
                    Vector256<short> rrHi = Avx2.Add(
                        Avx2.Add(
                            Avx2.MultiplyLow(Avx2.UnpackHigh(s8, zero).AsInt16(), saHi),
                            Avx2.MultiplyLow(Avx2.UnpackHigh(d8, zero).AsInt16(), invHi)),
                        v128);

                    Vector256<short> resLo = Avx2.ShiftRightLogical(Avx2.Add(rrLo, Avx2.ShiftRightLogical(rrLo, 8)), 8);
                    Vector256<short> resHi = Avx2.ShiftRightLogical(Avx2.Add(rrHi, Avx2.ShiftRightLogical(rrHi, 8)), 8);

                    Vector256<uint> outPx = Avx2.PackUnsignedSaturate(resLo, resHi).AsUInt32() | alphaMask;
                    outPx.StoreUnsafe(ref Unsafe.As<byte, uint>(ref dstByte));
                }
            }
            else if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && pxEnd - px >= 4)
            {
                px = BlendRadialInteriorSpanVector128(Buffer, Packed, Lut, rowByte, px, pxEnd, ry2, GradCx, InvGradR255, AllOpaqueLut);
            }

            if (AllOpaqueLut)
            {
                ref uint dstU = ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref bufRef, rowByte + (px << 2)));
                int end = pxEnd - px;
                for (int k = 0; k < end; k++)
                {
                    float rx = (px + k + 0.5f) - GradCx;
                    int li = Math.Clamp((int)(MathF.Sqrt((rx * rx) + ry2) * InvGradR255 + 0.5f), 0, 255);
                    Unsafe.Add(ref dstU, k) = Unsafe.Add(ref lutRef, li);
                }
                return;
            }

            for (; px < pxEnd; px++)
            {
                float rx = (px + 0.5f) - GradCx;
                int li = Math.Clamp((int)(MathF.Sqrt((rx * rx) + ry2) * InvGradR255 + 0.5f), 0, 255);
                BlendRadialPixelInline(Buffer, rowByte + (px * 4), Lut[li]);
            }
        }
    }
}
