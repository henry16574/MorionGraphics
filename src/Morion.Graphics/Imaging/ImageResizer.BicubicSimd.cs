using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class ImageResizer
{
    /// <summary>
    /// 水平方向 4-tap Bicubic（不透明影像特化）：無 Alpha 預乘、無 Clamp 分支，
    /// 採用預先計算之 <paramref name="sxOff"/> 位元組偏移與正規化權重 <paramref name="wxArr"/>。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RenderBicubicHorizontalOpaqueRow(
        byte[] src,
        int srcRowBytes,
        float[] dstRowBuf,
        int dstRowFloatsOffset,
        int targetWidth,
        int[] sxOff,
        float[] wxArr)
    {
        if (targetWidth <= 0)
            return;
        ref byte sRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(src), srcRowBytes);
        ref float dRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dstRowBuf), dstRowFloatsOffset);
        ref int sxRef = ref MemoryMarshal.GetArrayDataReference(sxOff);
        ref float wRef = ref MemoryMarshal.GetArrayDataReference(wxArr);

        int x = 0;
        if (Avx512F.IsSupported && BitConverter.IsLittleEndian && targetWidth >= 4)
        {
            Vector512<int> perm0 = Vector512.Create(0, 0, 0, 0, 4, 4, 4, 4, 8, 8, 8, 8, 12, 12, 12, 12);
            Vector512<int> perm1 = Vector512.Create(1, 1, 1, 1, 5, 5, 5, 5, 9, 9, 9, 9, 13, 13, 13, 13);
            Vector512<int> perm2 = Vector512.Create(2, 2, 2, 2, 6, 6, 6, 6, 10, 10, 10, 10, 14, 14, 14, 14);
            Vector512<int> perm3 = Vector512.Create(3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);

            for (; x + 4 <= targetWidth; x += 4)
            {
                int xo = x << 2;
                nuint fo = (nuint)xo;

                Vector512<float> wPack = Vector512.LoadUnsafe(ref wRef, fo);
                Vector512<float> vw0 = Avx512F.PermuteVar16x32(wPack, perm0);
                Vector512<float> vw1 = Avx512F.PermuteVar16x32(wPack, perm1);
                Vector512<float> vw2 = Avx512F.PermuteVar16x32(wPack, perm2);
                Vector512<float> vw3 = Avx512F.PermuteVar16x32(wPack, perm3);

                ref int sx = ref Unsafe.Add(ref sxRef, xo);
                Vector128<byte> p0 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 0))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 4))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 8))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 12)))).AsByte();
                Vector128<byte> p1 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 1))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 5))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 9))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 13)))).AsByte();
                Vector128<byte> p2 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 6))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 10))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 14)))).AsByte();
                Vector128<byte> p3 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 3))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 7))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 11))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 15)))).AsByte();

                Vector512<float> f0 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(p0));
                Vector512<float> f1 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(p1));
                Vector512<float> f2 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(p2));
                Vector512<float> f3 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(p3));

                Vector512<float> acc = Avx512F.FusedMultiplyAdd(f3, vw3,
                    Avx512F.FusedMultiplyAdd(f2, vw2,
                    Avx512F.FusedMultiplyAdd(f1, vw1, f0 * vw0)));
                acc.StoreUnsafe(ref dRef, fo);
            }
        }
        else if (Avx2.IsSupported && Fma.IsSupported && BitConverter.IsLittleEndian && targetWidth >= 2)
        {
            for (; x + 2 <= targetWidth; x += 2)
            {
                int xo = x << 2;
                nuint fo = (nuint)xo;

                Vector256<float> wPack = Vector256.LoadUnsafe(ref wRef, fo);
                Vector256<float> vw0 = Avx.Shuffle(wPack, wPack, 0x00);
                Vector256<float> vw1 = Avx.Shuffle(wPack, wPack, 0x55);
                Vector256<float> vw2 = Avx.Shuffle(wPack, wPack, 0xAA);
                Vector256<float> vw3 = Avx.Shuffle(wPack, wPack, 0xFF);

                ref int sx = ref Unsafe.Add(ref sxRef, xo);
                Vector128<byte> p0 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 0))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 4))), 0u, 0u).AsByte();
                Vector128<byte> p1 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 1))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 5))), 0u, 0u).AsByte();
                Vector128<byte> p2 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 6))), 0u, 0u).AsByte();
                Vector128<byte> p3 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 3))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 7))), 0u, 0u).AsByte();

                Vector256<float> f0 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(p0));
                Vector256<float> f1 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(p1));
                Vector256<float> f2 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(p2));
                Vector256<float> f3 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(p3));

                Vector256<float> acc = Fma.MultiplyAdd(f3, vw3,
                    Fma.MultiplyAdd(f2, vw2,
                    Fma.MultiplyAdd(f1, vw1, f0 * vw0)));
                acc.StoreUnsafe(ref dRef, fo);
            }
        }
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && x < targetWidth)
        {
            RenderBicubicHorizontalOpaqueVector128Core(ref sRef, ref dRef, ref sxRef, ref wRef, x, targetWidth);
            return;
        }

        for (; x < targetWidth; x++)
        {
            int xo = x << 2;
            int o0 = Unsafe.Add(ref sxRef, xo);
            int o1 = Unsafe.Add(ref sxRef, xo + 1);
            int o2 = Unsafe.Add(ref sxRef, xo + 2);
            int o3 = Unsafe.Add(ref sxRef, xo + 3);
            float w0 = Unsafe.Add(ref wRef, xo);
            float w1 = Unsafe.Add(ref wRef, xo + 1);
            float w2 = Unsafe.Add(ref wRef, xo + 2);
            float w3 = Unsafe.Add(ref wRef, xo + 3);

            Unsafe.Add(ref dRef, xo) = (Unsafe.Add(ref sRef, o0) * w0) + (Unsafe.Add(ref sRef, o1) * w1) + (Unsafe.Add(ref sRef, o2) * w2) + (Unsafe.Add(ref sRef, o3) * w3);
            Unsafe.Add(ref dRef, xo + 1) = (Unsafe.Add(ref sRef, o0 + 1) * w0) + (Unsafe.Add(ref sRef, o1 + 1) * w1) + (Unsafe.Add(ref sRef, o2 + 1) * w2) + (Unsafe.Add(ref sRef, o3 + 1) * w3);
            Unsafe.Add(ref dRef, xo + 2) = (Unsafe.Add(ref sRef, o0 + 2) * w0) + (Unsafe.Add(ref sRef, o1 + 2) * w1) + (Unsafe.Add(ref sRef, o2 + 2) * w2) + (Unsafe.Add(ref sRef, o3 + 2) * w3);
            Unsafe.Add(ref dRef, xo + 3) = 255f;
        }
    }

    /// <summary>跨平台 1-px (RGBA) <see cref="Vector128{T}"/> Bicubic 不透明水平列核心（供測試與基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void RenderBicubicHorizontalOpaqueRowVector128(
        byte[] src, int srcRowBytes, float[] dstRowBuf, int dstRowFloatsOffset,
        int targetWidth, int[] sxOff, float[] wxArr)
    {
        if (targetWidth <= 0)
            return;
        ref byte sRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(src), srcRowBytes);
        ref float dRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dstRowBuf), dstRowFloatsOffset);
        ref int sxRef = ref MemoryMarshal.GetArrayDataReference(sxOff);
        ref float wRef = ref MemoryMarshal.GetArrayDataReference(wxArr);

        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            RenderBicubicHorizontalOpaqueVector128Core(ref sRef, ref dRef, ref sxRef, ref wRef, 0, targetWidth);
            return;
        }

        for (int x = 0; x < targetWidth; x++)
        {
            int xo = x << 2;
            int o0 = Unsafe.Add(ref sxRef, xo), o1 = Unsafe.Add(ref sxRef, xo + 1), o2 = Unsafe.Add(ref sxRef, xo + 2), o3 = Unsafe.Add(ref sxRef, xo + 3);
            float w0 = Unsafe.Add(ref wRef, xo), w1 = Unsafe.Add(ref wRef, xo + 1), w2 = Unsafe.Add(ref wRef, xo + 2), w3 = Unsafe.Add(ref wRef, xo + 3);
            Unsafe.Add(ref dRef, xo) = (Unsafe.Add(ref sRef, o0) * w0) + (Unsafe.Add(ref sRef, o1) * w1) + (Unsafe.Add(ref sRef, o2) * w2) + (Unsafe.Add(ref sRef, o3) * w3);
            Unsafe.Add(ref dRef, xo + 1) = (Unsafe.Add(ref sRef, o0 + 1) * w0) + (Unsafe.Add(ref sRef, o1 + 1) * w1) + (Unsafe.Add(ref sRef, o2 + 1) * w2) + (Unsafe.Add(ref sRef, o3 + 1) * w3);
            Unsafe.Add(ref dRef, xo + 2) = (Unsafe.Add(ref sRef, o0 + 2) * w0) + (Unsafe.Add(ref sRef, o1 + 2) * w1) + (Unsafe.Add(ref sRef, o2 + 2) * w2) + (Unsafe.Add(ref sRef, o3 + 2) * w3);
            Unsafe.Add(ref dRef, xo + 3) = 255f;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RenderBicubicHorizontalOpaqueVector128Core(
        ref byte sRef, ref float dRef, ref int sxRef, ref float wRef, int x, int targetWidth)
    {
        for (; x < targetWidth; x++)
        {
            int xo = x << 2;
            ref int sx = ref Unsafe.Add(ref sxRef, xo);
            ref float w = ref Unsafe.Add(ref wRef, xo);

            Vector128<float> f0 = Vector128.ConvertToSingle(Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 0)))).AsByte())).AsInt32());
            Vector128<float> f1 = Vector128.ConvertToSingle(Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 1)))).AsByte())).AsInt32());
            Vector128<float> f2 = Vector128.ConvertToSingle(Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 2)))).AsByte())).AsInt32());
            Vector128<float> f3 = Vector128.ConvertToSingle(Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 3)))).AsByte())).AsInt32());

            Vector128<float> acc = Vector128.MultiplyAddEstimate(f3, Vector128.Create(Unsafe.Add(ref w, 3)),
                Vector128.MultiplyAddEstimate(f2, Vector128.Create(Unsafe.Add(ref w, 2)),
                Vector128.MultiplyAddEstimate(f1, Vector128.Create(Unsafe.Add(ref w, 1)),
                f0 * Vector128.Create(Unsafe.Add(ref w, 0)))));
            acc.StoreUnsafe(ref dRef, (nuint)xo);
        }
    }

    /// <summary>
    /// 水平方向 4-tap Bicubic（含半透明 Alpha 預乘）：輸出 (R*A, G*A, B*A, A) 加權和，
    /// 採用預先計算之 <paramref name="sxOff"/> 位元組偏移，免除內層 Clamp。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RenderBicubicHorizontalAlphaRow(
        byte[] src,
        int srcRowBytes,
        float[] dstRowBuf,
        int dstRowFloatsOffset,
        int targetWidth,
        int[] sxOff,
        float[] wxArr)
    {
        if (targetWidth <= 0)
            return;
        ref byte sRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(src), srcRowBytes);
        ref float dRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dstRowBuf), dstRowFloatsOffset);
        ref int sxRef = ref MemoryMarshal.GetArrayDataReference(sxOff);
        ref float wRef = ref MemoryMarshal.GetArrayDataReference(wxArr);

        int x = 0;
        if (Avx512F.IsSupported && BitConverter.IsLittleEndian && targetWidth >= 4)
        {
            Vector512<int> perm0 = Vector512.Create(0, 0, 0, 0, 4, 4, 4, 4, 8, 8, 8, 8, 12, 12, 12, 12);
            Vector512<int> perm1 = Vector512.Create(1, 1, 1, 1, 5, 5, 5, 5, 9, 9, 9, 9, 13, 13, 13, 13);
            Vector512<int> perm2 = Vector512.Create(2, 2, 2, 2, 6, 6, 6, 6, 10, 10, 10, 10, 14, 14, 14, 14);
            Vector512<int> perm3 = Vector512.Create(3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
            Vector512<float> alphaSelect = Vector512.Create(0, 0, 0, -1, 0, 0, 0, -1, 0, 0, 0, -1, 0, 0, 0, -1).AsSingle();
            Vector512<float> vOne = Vector512.Create(1f);

            for (; x + 4 <= targetWidth; x += 4)
            {
                int xo = x << 2;
                nuint fo = (nuint)xo;

                Vector512<float> wPack = Vector512.LoadUnsafe(ref wRef, fo);
                Vector512<float> vw0 = Avx512F.PermuteVar16x32(wPack, perm0);
                Vector512<float> vw1 = Avx512F.PermuteVar16x32(wPack, perm1);
                Vector512<float> vw2 = Avx512F.PermuteVar16x32(wPack, perm2);
                Vector512<float> vw3 = Avx512F.PermuteVar16x32(wPack, perm3);

                ref int sx = ref Unsafe.Add(ref sxRef, xo);
                Vector128<byte> p0 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 0))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 4))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 8))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 12)))).AsByte();
                Vector128<byte> p1 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 1))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 5))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 9))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 13)))).AsByte();
                Vector128<byte> p2 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 6))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 10))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 14)))).AsByte();
                Vector128<byte> p3 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 3))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 7))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 11))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 15)))).AsByte();

                Vector512<float> f0 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(p0));
                Vector512<float> f1 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(p1));
                Vector512<float> f2 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(p2));
                Vector512<float> f3 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(p3));

                f0 *= Vector512.ConditionalSelect(alphaSelect, vOne, Avx512F.PermuteVar16x32(f0, perm3));
                f1 *= Vector512.ConditionalSelect(alphaSelect, vOne, Avx512F.PermuteVar16x32(f1, perm3));
                f2 *= Vector512.ConditionalSelect(alphaSelect, vOne, Avx512F.PermuteVar16x32(f2, perm3));
                f3 *= Vector512.ConditionalSelect(alphaSelect, vOne, Avx512F.PermuteVar16x32(f3, perm3));

                Vector512<float> acc = Avx512F.FusedMultiplyAdd(f3, vw3,
                    Avx512F.FusedMultiplyAdd(f2, vw2,
                    Avx512F.FusedMultiplyAdd(f1, vw1, f0 * vw0)));
                acc.StoreUnsafe(ref dRef, fo);
            }
        }
        else if (Avx2.IsSupported && Fma.IsSupported && BitConverter.IsLittleEndian && targetWidth >= 2)
        {
            Vector256<float> alphaSelect = Vector256.Create(0, 0, 0, -1, 0, 0, 0, -1).AsSingle();
            Vector256<float> vOne = Vector256.Create(1f);

            for (; x + 2 <= targetWidth; x += 2)
            {
                int xo = x << 2;
                nuint fo = (nuint)xo;

                Vector256<float> wPack = Vector256.LoadUnsafe(ref wRef, fo);
                Vector256<float> vw0 = Avx.Shuffle(wPack, wPack, 0x00);
                Vector256<float> vw1 = Avx.Shuffle(wPack, wPack, 0x55);
                Vector256<float> vw2 = Avx.Shuffle(wPack, wPack, 0xAA);
                Vector256<float> vw3 = Avx.Shuffle(wPack, wPack, 0xFF);

                ref int sx = ref Unsafe.Add(ref sxRef, xo);
                Vector128<byte> p0 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 0))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 4))), 0u, 0u).AsByte();
                Vector128<byte> p1 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 1))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 5))), 0u, 0u).AsByte();
                Vector128<byte> p2 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 2))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 6))), 0u, 0u).AsByte();
                Vector128<byte> p3 = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 3))),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 7))), 0u, 0u).AsByte();

                Vector256<float> f0 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(p0));
                Vector256<float> f1 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(p1));
                Vector256<float> f2 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(p2));
                Vector256<float> f3 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(p3));

                f0 *= Avx.BlendVariable(Avx.Shuffle(f0, f0, 0xFF), vOne, alphaSelect);
                f1 *= Avx.BlendVariable(Avx.Shuffle(f1, f1, 0xFF), vOne, alphaSelect);
                f2 *= Avx.BlendVariable(Avx.Shuffle(f2, f2, 0xFF), vOne, alphaSelect);
                f3 *= Avx.BlendVariable(Avx.Shuffle(f3, f3, 0xFF), vOne, alphaSelect);

                Vector256<float> acc = Fma.MultiplyAdd(f3, vw3,
                    Fma.MultiplyAdd(f2, vw2,
                    Fma.MultiplyAdd(f1, vw1, f0 * vw0)));
                acc.StoreUnsafe(ref dRef, fo);
            }
        }

        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && x < targetWidth)
        {
            RenderBicubicHorizontalAlphaVector128Core(ref sRef, ref dRef, ref sxRef, ref wRef, x, targetWidth);
            return;
        }

        for (; x < targetWidth; x++)
        {
            int xo = x << 2;
            int o0 = Unsafe.Add(ref sxRef, xo);
            int o1 = Unsafe.Add(ref sxRef, xo + 1);
            int o2 = Unsafe.Add(ref sxRef, xo + 2);
            int o3 = Unsafe.Add(ref sxRef, xo + 3);
            float aw0 = Unsafe.Add(ref sRef, o0 + 3) * Unsafe.Add(ref wRef, xo);
            float aw1 = Unsafe.Add(ref sRef, o1 + 3) * Unsafe.Add(ref wRef, xo + 1);
            float aw2 = Unsafe.Add(ref sRef, o2 + 3) * Unsafe.Add(ref wRef, xo + 2);
            float aw3 = Unsafe.Add(ref sRef, o3 + 3) * Unsafe.Add(ref wRef, xo + 3);

            Unsafe.Add(ref dRef, xo) = (Unsafe.Add(ref sRef, o0) * aw0) + (Unsafe.Add(ref sRef, o1) * aw1) + (Unsafe.Add(ref sRef, o2) * aw2) + (Unsafe.Add(ref sRef, o3) * aw3);
            Unsafe.Add(ref dRef, xo + 1) = (Unsafe.Add(ref sRef, o0 + 1) * aw0) + (Unsafe.Add(ref sRef, o1 + 1) * aw1) + (Unsafe.Add(ref sRef, o2 + 1) * aw2) + (Unsafe.Add(ref sRef, o3 + 1) * aw3);
            Unsafe.Add(ref dRef, xo + 2) = (Unsafe.Add(ref sRef, o0 + 2) * aw0) + (Unsafe.Add(ref sRef, o1 + 2) * aw1) + (Unsafe.Add(ref sRef, o2 + 2) * aw2) + (Unsafe.Add(ref sRef, o3 + 2) * aw3);
            Unsafe.Add(ref dRef, xo + 3) = aw0 + aw1 + aw2 + aw3;
        }
    }

    /// <summary>跨平台 1-px (RGBA) <see cref="Vector128{T}"/> Bicubic 含 Alpha 預乘水平列核心（供測試與基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void RenderBicubicHorizontalAlphaRowVector128(
        byte[] src, int srcRowBytes, float[] dstRowBuf, int dstRowFloatsOffset,
        int targetWidth, int[] sxOff, float[] wxArr)
    {
        if (targetWidth <= 0)
            return;
        ref byte sRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(src), srcRowBytes);
        ref float dRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dstRowBuf), dstRowFloatsOffset);
        ref int sxRef = ref MemoryMarshal.GetArrayDataReference(sxOff);
        ref float wRef = ref MemoryMarshal.GetArrayDataReference(wxArr);

        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            RenderBicubicHorizontalAlphaVector128Core(ref sRef, ref dRef, ref sxRef, ref wRef, 0, targetWidth);
            return;
        }

        for (int x = 0; x < targetWidth; x++)
        {
            int xo = x << 2;
            int o0 = Unsafe.Add(ref sxRef, xo), o1 = Unsafe.Add(ref sxRef, xo + 1), o2 = Unsafe.Add(ref sxRef, xo + 2), o3 = Unsafe.Add(ref sxRef, xo + 3);
            float aw0 = Unsafe.Add(ref sRef, o0 + 3) * Unsafe.Add(ref wRef, xo);
            float aw1 = Unsafe.Add(ref sRef, o1 + 3) * Unsafe.Add(ref wRef, xo + 1);
            float aw2 = Unsafe.Add(ref sRef, o2 + 3) * Unsafe.Add(ref wRef, xo + 2);
            float aw3 = Unsafe.Add(ref sRef, o3 + 3) * Unsafe.Add(ref wRef, xo + 3);

            Unsafe.Add(ref dRef, xo) = (Unsafe.Add(ref sRef, o0) * aw0) + (Unsafe.Add(ref sRef, o1) * aw1) + (Unsafe.Add(ref sRef, o2) * aw2) + (Unsafe.Add(ref sRef, o3) * aw3);
            Unsafe.Add(ref dRef, xo + 1) = (Unsafe.Add(ref sRef, o0 + 1) * aw0) + (Unsafe.Add(ref sRef, o1 + 1) * aw1) + (Unsafe.Add(ref sRef, o2 + 1) * aw2) + (Unsafe.Add(ref sRef, o3 + 1) * aw3);
            Unsafe.Add(ref dRef, xo + 2) = (Unsafe.Add(ref sRef, o0 + 2) * aw0) + (Unsafe.Add(ref sRef, o1 + 2) * aw1) + (Unsafe.Add(ref sRef, o2 + 2) * aw2) + (Unsafe.Add(ref sRef, o3 + 2) * aw3);
            Unsafe.Add(ref dRef, xo + 3) = aw0 + aw1 + aw2 + aw3;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RenderBicubicHorizontalAlphaVector128Core(
        ref byte sRef, ref float dRef, ref int sxRef, ref float wRef, int x, int targetWidth)
    {
        Vector128<float> alphaSelect = Vector128.Create(0, 0, 0, -1).AsSingle();
        Vector128<float> vOne = Vector128.Create(1f);
        Vector128<int> vAlphaIdx = Vector128.Create(3, 3, 3, 3);
        for (; x < targetWidth; x++)
        {
            int xo = x << 2;
            ref int sx = ref Unsafe.Add(ref sxRef, xo);
            ref float w = ref Unsafe.Add(ref wRef, xo);

            Vector128<float> f0 = Vector128.ConvertToSingle(Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 0)))).AsByte())).AsInt32());
            Vector128<float> f1 = Vector128.ConvertToSingle(Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 1)))).AsByte())).AsInt32());
            Vector128<float> f2 = Vector128.ConvertToSingle(Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 2)))).AsByte())).AsInt32());
            Vector128<float> f3 = Vector128.ConvertToSingle(Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sRef, Unsafe.Add(ref sx, 3)))).AsByte())).AsInt32());

            f0 *= Vector128.ConditionalSelect(alphaSelect, vOne, Vector128.Shuffle(f0, vAlphaIdx));
            f1 *= Vector128.ConditionalSelect(alphaSelect, vOne, Vector128.Shuffle(f1, vAlphaIdx));
            f2 *= Vector128.ConditionalSelect(alphaSelect, vOne, Vector128.Shuffle(f2, vAlphaIdx));
            f3 *= Vector128.ConditionalSelect(alphaSelect, vOne, Vector128.Shuffle(f3, vAlphaIdx));

            Vector128<float> acc = Vector128.MultiplyAddEstimate(f3, Vector128.Create(Unsafe.Add(ref w, 3)),
                Vector128.MultiplyAddEstimate(f2, Vector128.Create(Unsafe.Add(ref w, 2)),
                Vector128.MultiplyAddEstimate(f1, Vector128.Create(Unsafe.Add(ref w, 1)),
                f0 * Vector128.Create(Unsafe.Add(ref w, 0)))));
            acc.StoreUnsafe(ref dRef, (nuint)xo);
        }
    }

    /// <summary>
    /// 垂直方向 4-tap Bicubic（不透明影像特化）：免除 PermuteVar、Reciprocal14 與除法，直接輸出 A=255。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RenderBicubicVerticalOpaqueRow(
        float[] ring,
        int rowFloats,
        byte[] dst,
        int dstRow,
        int targetWidth,
        int slot0,
        int slot1,
        int slot2,
        int slot3,
        float w0,
        float w1,
        float w2,
        float w3)
    {
        if (targetWidth <= 0)
            return;
        ref float tRef = ref MemoryMarshal.GetArrayDataReference(ring);
        ref float t0 = ref Unsafe.Add(ref tRef, slot0 * rowFloats);
        ref float t1 = ref Unsafe.Add(ref tRef, slot1 * rowFloats);
        ref float t2 = ref Unsafe.Add(ref tRef, slot2 * rowFloats);
        ref float t3 = ref Unsafe.Add(ref tRef, slot3 * rowFloats);
        ref byte dRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dst), dstRow);

        bool weightsFinite = float.IsFinite(w0) && float.IsFinite(w1) && float.IsFinite(w2) && float.IsFinite(w3);
        int x = 0;
        if (weightsFinite && Avx512F.IsSupported && BitConverter.IsLittleEndian && targetWidth >= 4)
        {
            Vector512<float> vw0 = Vector512.Create(w0), vw1 = Vector512.Create(w1), vw2 = Vector512.Create(w2), vw3 = Vector512.Create(w3);
            Vector512<float> vZero = Vector512<float>.Zero, v255 = Vector512.Create(255f);
            Vector128<uint> vAlpha = Vector128.Create(0xFF000000u);

            for (; x + 4 <= targetWidth; x += 4)
            {
                nuint fo = (nuint)(x << 2);
                Vector512<float> acc = Avx512F.FusedMultiplyAdd(Vector512.LoadUnsafe(ref t3, fo), vw3,
                    Avx512F.FusedMultiplyAdd(Vector512.LoadUnsafe(ref t2, fo), vw2,
                    Avx512F.FusedMultiplyAdd(Vector512.LoadUnsafe(ref t1, fo), vw1,
                    Vector512.LoadUnsafe(ref t0, fo) * vw0)));
                Vector512<int> rgbI = Avx512F.ConvertToVector512Int32(Avx512F.Min(v255, Avx512F.Max(vZero, acc)));
                Vector256<short> s16 = Avx512F.ConvertToVector256Int16WithSaturation(rgbI);
                Vector128<byte> u8 = Sse2.Or(Sse2.PackUnsignedSaturate(s16.GetLower(), s16.GetUpper()).AsUInt32(), vAlpha).AsByte();
                u8.StoreUnsafe(ref Unsafe.Add(ref dRef, fo));
            }
        }
        else if (weightsFinite && Avx2.IsSupported && Fma.IsSupported && BitConverter.IsLittleEndian && targetWidth >= 2)
        {
            Vector256<float> vw0 = Vector256.Create(w0), vw1 = Vector256.Create(w1), vw2 = Vector256.Create(w2), vw3 = Vector256.Create(w3);
            Vector256<float> vZero = Vector256<float>.Zero, v255 = Vector256.Create(255f);
            Vector128<uint> vAlpha = Vector128.Create(0xFF000000u);

            for (; x + 2 <= targetWidth; x += 2)
            {
                nuint fo = (nuint)(x << 2);
                Vector256<float> acc = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref t3, fo), vw3,
                    Fma.MultiplyAdd(Vector256.LoadUnsafe(ref t2, fo), vw2,
                    Fma.MultiplyAdd(Vector256.LoadUnsafe(ref t1, fo), vw1,
                    Vector256.LoadUnsafe(ref t0, fo) * vw0)));
                Vector256<int> rgbI = Avx.ConvertToVector256Int32(Avx.Min(v255, Avx.Max(vZero, acc)));
                Vector128<short> s16 = Sse2.PackSignedSaturate(rgbI.GetLower(), rgbI.GetUpper());
                Vector128<byte> u8 = Sse2.Or(Sse2.PackUnsignedSaturate(s16, s16).AsUInt32(), vAlpha).AsByte();
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, fo), u8.AsUInt64().ToScalar());
            }
        }
        if (weightsFinite && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && x < targetWidth)
        {
            RenderBicubicVerticalOpaqueVector128Core(ref t0, ref t1, ref t2, ref t3, ref dRef, x, targetWidth, w0, w1, w2, w3);
            return;
        }

        for (; x < targetWidth; x++)
        {
            int xOff = x << 2;
            float sumR = (Unsafe.Add(ref t0, xOff) * w0) + (Unsafe.Add(ref t1, xOff) * w1) + (Unsafe.Add(ref t2, xOff) * w2) + (Unsafe.Add(ref t3, xOff) * w3);
            float sumG = (Unsafe.Add(ref t0, xOff + 1) * w0) + (Unsafe.Add(ref t1, xOff + 1) * w1) + (Unsafe.Add(ref t2, xOff + 1) * w2) + (Unsafe.Add(ref t3, xOff + 1) * w3);
            float sumB = (Unsafe.Add(ref t0, xOff + 2) * w0) + (Unsafe.Add(ref t1, xOff + 2) * w1) + (Unsafe.Add(ref t2, xOff + 2) * w2) + (Unsafe.Add(ref t3, xOff + 2) * w3);
            uint px = (uint)(byte)Math.Clamp(MathF.Round(sumR), 0f, 255f)
                | ((uint)(byte)Math.Clamp(MathF.Round(sumG), 0f, 255f) << 8)
                | ((uint)(byte)Math.Clamp(MathF.Round(sumB), 0f, 255f) << 16)
                | 0xFF000000u;
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, xOff), px);
        }
    }

    /// <summary>跨平台 1-px (RGBA) <see cref="Vector128{T}"/> Bicubic 不透明垂直列核心（供測試與基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void RenderBicubicVerticalOpaqueRowVector128(
        float[] ring, int rowFloats, byte[] dst, int dstRow, int targetWidth,
        int slot0, int slot1, int slot2, int slot3,
        float w0, float w1, float w2, float w3)
    {
        if (targetWidth <= 0)
            return;
        ref float tRef = ref MemoryMarshal.GetArrayDataReference(ring);
        ref float t0 = ref Unsafe.Add(ref tRef, slot0 * rowFloats);
        ref float t1 = ref Unsafe.Add(ref tRef, slot1 * rowFloats);
        ref float t2 = ref Unsafe.Add(ref tRef, slot2 * rowFloats);
        ref float t3 = ref Unsafe.Add(ref tRef, slot3 * rowFloats);
        ref byte dRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dst), dstRow);

        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && float.IsFinite(w0) && float.IsFinite(w1) && float.IsFinite(w2) && float.IsFinite(w3))
        {
            RenderBicubicVerticalOpaqueVector128Core(ref t0, ref t1, ref t2, ref t3, ref dRef, 0, targetWidth, w0, w1, w2, w3);
            return;
        }

        for (int x = 0; x < targetWidth; x++)
        {
            int xOff = x << 2;
            float sumR = (Unsafe.Add(ref t0, xOff) * w0) + (Unsafe.Add(ref t1, xOff) * w1) + (Unsafe.Add(ref t2, xOff) * w2) + (Unsafe.Add(ref t3, xOff) * w3);
            float sumG = (Unsafe.Add(ref t0, xOff + 1) * w0) + (Unsafe.Add(ref t1, xOff + 1) * w1) + (Unsafe.Add(ref t2, xOff + 1) * w2) + (Unsafe.Add(ref t3, xOff + 1) * w3);
            float sumB = (Unsafe.Add(ref t0, xOff + 2) * w0) + (Unsafe.Add(ref t1, xOff + 2) * w1) + (Unsafe.Add(ref t2, xOff + 2) * w2) + (Unsafe.Add(ref t3, xOff + 2) * w3);
            uint px = (uint)(byte)Math.Clamp(MathF.Round(sumR), 0f, 255f)
                | ((uint)(byte)Math.Clamp(MathF.Round(sumG), 0f, 255f) << 8)
                | ((uint)(byte)Math.Clamp(MathF.Round(sumB), 0f, 255f) << 16)
                | 0xFF000000u;
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, xOff), px);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RenderBicubicVerticalOpaqueVector128Core(
        ref float t0, ref float t1, ref float t2, ref float t3, ref byte dRef,
        int x, int targetWidth, float w0, float w1, float w2, float w3)
    {
        Vector128<float> vw0 = Vector128.Create(w0), vw1 = Vector128.Create(w1), vw2 = Vector128.Create(w2), vw3 = Vector128.Create(w3);
        Vector128<float> vZero = Vector128<float>.Zero, v255 = Vector128.Create(255f);

        for (; x < targetWidth; x++)
        {
            nuint fo = (nuint)(x << 2);
            Vector128<float> acc = Vector128.MultiplyAddEstimate(Vector128.LoadUnsafe(ref t3, fo), vw3,
                Vector128.MultiplyAddEstimate(Vector128.LoadUnsafe(ref t2, fo), vw2,
                Vector128.MultiplyAddEstimate(Vector128.LoadUnsafe(ref t1, fo), vw1,
                Vector128.LoadUnsafe(ref t0, fo) * vw0)));
            Vector128<int> rgbI = Vector128.ConvertToInt32(Vector128.Round(Vector128.Min(v255, Vector128.Max(vZero, acc))));
            uint px = (uint)rgbI.GetElement(0) | ((uint)rgbI.GetElement(1) << 8) | ((uint)rgbI.GetElement(2) << 16) | 0xFF000000u;
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, fo), px);
        }
    }
}
