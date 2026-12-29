using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static partial class Av1IntraEncoder
{
    /// <summary>
    /// 可攜式 <c>Vector128</c> Identity RGB（G, B, R）解交錯轉換。
    /// 於 <c>x86-64-v1</c>（<c>Sse2 &amp;&amp; !Ssse3</c>）採純位移遮罩＋<c>packssdw/packuswb</c>，嚴禁 <c>ShuffleNative</c>；
    /// 僅於 <c>!Sse2.IsSupported</c>（ARM64/WASM）使用索引嚴限 <c>[0..15]</c> 之 <c>ShuffleNative</c>。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ConvertIdentityRgbRowVector128(
        ReadOnlySpan<byte> src, int sRow,
        Span<byte> planeG, Span<byte> planeB, Span<byte> planeR, int dRow, int codedW)
    {
        ref byte srcBase = ref MemoryMarshal.GetReference(src);
        ref byte yBase = ref MemoryMarshal.GetReference(planeG);
        ref byte uBase = ref MemoryMarshal.GetReference(planeB);
        ref byte vBase = ref MemoryMarshal.GetReference(planeR);

        int x = 0;
        if (Sse2.IsSupported)
        {
            Vector128<uint> mask = Vector128.Create(0xFFu);
            for (; x + 4 <= codedW; x += 4)
            {
                Vector128<uint> px = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcBase, sRow + (x * 4))).AsUInt32();
                Vector128<int> r = (px & mask).AsInt32();
                Vector128<int> g = ((px >>> 8) & mask).AsInt32();
                Vector128<int> b = ((px >>> 16) & mask).AsInt32();
                Vector128<short> g16 = Sse2.PackSignedSaturate(g, g);
                Vector128<short> b16 = Sse2.PackSignedSaturate(b, b);
                Vector128<short> r16 = Sse2.PackSignedSaturate(r, r);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref yBase, dRow + x), Sse2.PackUnsignedSaturate(g16, g16).AsUInt32().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref uBase, dRow + x), Sse2.PackUnsignedSaturate(b16, b16).AsUInt32().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref vBase, dRow + x), Sse2.PackUnsignedSaturate(r16, r16).AsUInt32().ToScalar());
            }
        }
        else
        {
            Vector128<byte> idxG = Vector128.Create((byte)1, 5, 9, 13, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            Vector128<byte> idxB = Vector128.Create((byte)2, 6, 10, 14, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            Vector128<byte> idxR = Vector128.Create((byte)0, 4, 8, 12, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            for (; x + 4 <= codedW; x += 4)
            {
                Vector128<byte> px = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcBase, sRow + (x * 4)));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref yBase, dRow + x), Vector128.ShuffleNative(px, idxG).AsUInt32().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref uBase, dRow + x), Vector128.ShuffleNative(px, idxB).AsUInt32().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref vBase, dRow + x), Vector128.ShuffleNative(px, idxR).AsUInt32().ToScalar());
            }
        }

        for (; x < codedW; x++)
        {
            int o = sRow + (x * 4);
            Unsafe.Add(ref yBase, dRow + x) = Unsafe.Add(ref srcBase, o + 1);
            Unsafe.Add(ref uBase, dRow + x) = Unsafe.Add(ref srcBase, o + 2);
            Unsafe.Add(ref vBase, dRow + x) = Unsafe.Add(ref srcBase, o + 0);
        }
    }

    /// <summary>
    /// 可攜式 <c>Vector128</c> BT.601 全範圍 YUV 4:2:0 亮度轉換（純位移遮罩提取 R/G/B，零 Shuffle 與零雙重展開）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ConvertYuv420LumaRowVector128(
        ReadOnlySpan<byte> src, int sRow, Span<byte> planeY, int dRow, int codedW)
    {
        ref byte srcBase = ref MemoryMarshal.GetReference(src);
        ref byte yBase = ref MemoryMarshal.GetReference(planeY);

        Vector128<uint> mask = Vector128.Create(0xFFu);
        Vector128<int> v19595 = Vector128.Create(19595);
        Vector128<int> v38470 = Vector128.Create(38470);
        Vector128<int> v7471 = Vector128.Create(7471);
        Vector128<int> v32768 = Vector128.Create(32768);
        Vector128<int> vZero = Vector128<int>.Zero;
        Vector128<int> v255 = Vector128.Create(255);

        int x = 0;
        for (; x + 4 <= codedW; x += 4)
        {
            Vector128<uint> px = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcBase, sRow + (x * 4))).AsUInt32();
            Vector128<int> r = (px & mask).AsInt32();
            Vector128<int> g = ((px >>> 8) & mask).AsInt32();
            Vector128<int> b = ((px >>> 16) & mask).AsInt32();
            Vector128<int> luma = Vector128.ShiftRightArithmetic(((r * v19595) + (g * v38470)) + ((b * v7471) + v32768), 16);
            luma = Vector128.Clamp(luma, vZero, v255);
            uint packed;
            if (Sse2.IsSupported)
            {
                Vector128<short> p16 = Sse2.PackSignedSaturate(luma, luma);
                packed = Sse2.PackUnsignedSaturate(p16, p16).AsUInt32().ToScalar();
            }
            else
            {
                Vector128<ushort> u16 = Vector128.Narrow(luma.AsUInt32(), luma.AsUInt32());
                packed = Vector128.Narrow(u16, u16).AsUInt32().ToScalar();
            }
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref yBase, dRow + x), packed);
        }

        for (; x < codedW; x++)
        {
            int o = sRow + (x * 4);
            int r = Unsafe.Add(ref srcBase, o), g = Unsafe.Add(ref srcBase, o + 1), b = Unsafe.Add(ref srcBase, o + 2);
            int luma = ((19595 * r) + (38470 * g) + (7471 * b) + 32768) >> 16;
            Unsafe.Add(ref yBase, dRow + x) = (byte)Math.Clamp(luma, 0, 255);
        }
    }

    /// <summary>可攜式 <c>Vector128</c> 區塊絕對誤差總和（SAD，支援寬度 4 / 8 / 16，位元級一致於標量）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static long ComputeModeSadVector128(
        ReadOnlySpan<byte> orig, int dstOff, int stride, ReadOnlySpan<byte> pred, int w, int h)
    {
        if (w <= 0 || h <= 0) return 0L;
        ref byte oBase = ref Unsafe.Add(ref MemoryMarshal.GetReference(orig), dstOff);
        ref byte pBase = ref MemoryMarshal.GetReference(pred);
        Vector128<uint> acc = Vector128<uint>.Zero;

        if (w == 16)
        {
            for (int y = 0; y < h; y++)
            {
                Vector128<byte> vo = Vector128.LoadUnsafe(ref Unsafe.Add(ref oBase, (nint)((long)y * stride)));
                Vector128<byte> vp = Vector128.LoadUnsafe(ref Unsafe.Add(ref pBase, y * 16));
                Vector128<byte> diff = Vector128.Max(vo, vp) - Vector128.Min(vo, vp);
                Vector128<ushort> u16 = Vector128.WidenLower(diff) + Vector128.WidenUpper(diff);
                acc += Vector128.WidenLower(u16) + Vector128.WidenUpper(u16);
            }
            return Vector128.Sum(acc);
        }

        if (w == 8)
        {
            for (int y = 0; y < h; y++)
            {
                Vector128<byte> vo = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref oBase, (nint)((long)y * stride)))).AsByte();
                Vector128<byte> vp = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pBase, y * 8))).AsByte();
                Vector128<byte> diff = Vector128.Max(vo, vp) - Vector128.Min(vo, vp);
                Vector128<ushort> u16 = Vector128.WidenLower(diff);
                acc += Vector128.WidenLower(u16) + Vector128.WidenUpper(u16);
            }
            return Vector128.Sum(acc);
        }

        for (int y = 0; y < h; y++)
        {
            Vector128<byte> vo = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref oBase, (nint)((long)y * stride)))).AsByte();
            Vector128<byte> vp = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref pBase, y * 4))).AsByte();
            Vector128<byte> diff = Vector128.Max(vo, vp) - Vector128.Min(vo, vp);
            acc += Vector128.WidenLower(Vector128.WidenLower(diff));
        }
        return Vector128.Sum(acc);
    }

    /// <summary>可攜式 <c>Vector128</c> 殘差計算（<c>orig - recon</c>，位元級一致於標量）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ComputeResidualVector128(
        ReadOnlySpan<byte> orig, ReadOnlySpan<byte> recon, int dstOff, int stride, Span<int> res, int w, int h)
    {
        if (w <= 0 || h <= 0) return;
        ref byte oBase = ref Unsafe.Add(ref MemoryMarshal.GetReference(orig), dstOff);
        ref byte rcBase = ref Unsafe.Add(ref MemoryMarshal.GetReference(recon), dstOff);
        ref int resBase = ref MemoryMarshal.GetReference(res);

        for (int y = 0; y < h; y++)
        {
            long sRow = (long)y * stride;
            int rRow = y * w;
            int x = 0;
            for (; x + 4 <= w; x += 4)
            {
                Vector128<byte> bo = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref oBase, (nint)(sRow + x)))).AsByte();
                Vector128<byte> br = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref rcBase, (nint)(sRow + x)))).AsByte();
                Vector128<int> vo, vr;
                if (Sse2.IsSupported)
                {
                    Vector128<ushort> uo = Sse2.UnpackLow(bo, Vector128<byte>.Zero).AsUInt16();
                    Vector128<ushort> ur = Sse2.UnpackLow(br, Vector128<byte>.Zero).AsUInt16();
                    vo = Sse2.UnpackLow(uo, Vector128<ushort>.Zero).AsInt32();
                    vr = Sse2.UnpackLow(ur, Vector128<ushort>.Zero).AsInt32();
                }
                else
                {
                    vo = Vector128.WidenLower(Vector128.WidenLower(bo)).AsInt32();
                    vr = Vector128.WidenLower(Vector128.WidenLower(br)).AsInt32();
                }
                (vo - vr).StoreUnsafe(ref resBase, (nuint)(rRow + x));
            }
            for (; x < w; x++)
                Unsafe.Add(ref resBase, rRow + x) =
                    Unsafe.Add(ref oBase, (nint)(sRow + x)) - Unsafe.Add(ref rcBase, (nint)(sRow + x));
        }
    }
}
