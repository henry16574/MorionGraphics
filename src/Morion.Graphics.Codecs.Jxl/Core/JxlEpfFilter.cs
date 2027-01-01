using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

using Morion.Graphics;
namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>
/// High-speed border-padded, branchless SIMD (<see cref="Vector256{T}"/> + <c>FMA</c>) implementation of
/// ISO/IEC 18181-1 §J.1 Edge-Preserving Filter (EPF0, EPF1, EPF2) matching <c>libjxl v0.7.0</c>
/// <c>stage_epf.cc</c> (<c>JXL_HIGH_PRECISION=1</c>). Zero <c>Mirror()</c> calls in inner loops.
/// </summary>
internal static partial class JxlEpfFilter
{
    private const float EpfMinSigma = -3.90524291751269967465540850526868f;
    private const int ParallelThresholdPixels = 32_768;

    private static readonly (int Dy, int Dx)[] Epf0Offsets =
    [
        (-2, 0), (-1, -1), (-1, 0), (-1, 1), (0, -2), (0, -1),
        (0, 1), (0, 2), (1, -1), (1, 0), (1, 1), (2, 0)
    ];

    private static readonly (int Dy, int Dx)[] Epf1Offsets =
    [
        (-1, 0), (0, -1), (0, 1), (1, 0)
    ];

    private static readonly (int Dy, int Dx)[] PlusPatchOffsets =
    [
        (0, 0), (-1, 0), (0, -1), (1, 0), (0, 1)
    ];

    private static Vector256<float> VZero { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256<float>.Zero; }
    private static Vector256<float> VOne { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256<float>.One; }
    private static Vector256<float> VAbsMask { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu)); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Mirror(int idx, int size)
    {
        if (size <= 1) return 0;
        while (idx < 0 || idx >= size)
        {
            if (idx < 0) idx = -1 - idx;
            else idx = (2 * size) - 1 - idx;
        }
        return idx;
    }

    /// <summary>
    /// Applies EPF0 (if iters ≥ 3), EPF1 (if iters ≥ 1), and EPF2 (if iters ≥ 2) in-place on <paramref name="xyb"/>.
    /// </summary>
    public static void ApplyEpf(
        float[][] xyb, int w, int h, JxlRestorationFilter rf, float[] sigmaMap, int xBlocks)
    {
        if (rf.EpfIters <= 0 || w <= 0 || h <= 0 || sigmaMap.Length == 0 || xBlocks <= 0)
            return;

        int maxPad = rf.EpfIters >= 3 ? 3 : 2;
        int pw = w + (2 * maxPad);
        int ph = h + (2 * maxPad);
        int padLen = pw * ph;

        float[] padA0 = ArrayPool<float>.Shared.Rent(padLen);
        float[] padA1 = ArrayPool<float>.Shared.Rent(padLen);
        float[] padA2 = ArrayPool<float>.Shared.Rent(padLen);
        float[]? padB0 = null, padB1 = null, padB2 = null;
        try
        {
            // Initial single mirror-pad copy from xyb -> padA.
            if (MorionExecutionOptions.EnableIntraImageMultiThreading && w * h >= ParallelThresholdPixels && Environment.ProcessorCount > 1)
                FillMirroredPadParallel(xyb, padA0, padA1, padA2, w, h, maxPad, pw);
            else
            {
                FillMirroredPad(xyb[0], padA0, w, h, maxPad, pw);
                FillMirroredPad(xyb[1], padA1, w, h, maxPad, pw);
                FillMirroredPad(xyb[2], padA2, w, h, maxPad, pw);
            }

            if (rf.EpfIters >= 2)
            {
                padB0 = ArrayPool<float>.Shared.Rent(padLen);
                padB1 = ArrayPool<float>.Shared.Rent(padLen);
                padB2 = ArrayPool<float>.Shared.Rent(padLen);
            }

            if (rf.EpfIters >= 3)
            {
                // EPF0: padA -> padB (ping-pong, zero interior copy)
                RunPatchStage(padA0, padA1, padA2, pw, maxPad, padB0!, padB1!, padB2!, pw, maxPad, w, h, rf, sigmaMap, xBlocks,
                    Epf0Offsets, rf.EpfPass0SigmaScale * 1.65f);
                FillBordersOnly(padB0!, w, h, maxPad, pw);
                FillBordersOnly(padB1!, w, h, maxPad, pw);
                FillBordersOnly(padB2!, w, h, maxPad, pw);

                // EPF1: padB -> padA (ping-pong, zero interior copy)
                RunPatchStage(padB0!, padB1!, padB2!, pw, maxPad, padA0, padA1, padA2, pw, maxPad, w, h, rf, sigmaMap, xBlocks,
                    Epf1Offsets, 1.65f);
                FillBordersOnly(padA0, w, h, maxPad, pw);
                FillBordersOnly(padA1, w, h, maxPad, pw);
                FillBordersOnly(padA2, w, h, maxPad, pw);

                // EPF2: padA -> xyb (final stage writes directly back)
                RunPointStage(padA0, padA1, padA2, pw, maxPad, xyb[0], xyb[1], xyb[2], w, h, rf, sigmaMap, xBlocks,
                    rf.EpfPass2SigmaScale * 1.65f);
            }
            else if (rf.EpfIters == 2)
            {
                // EPF1: padA -> padB (ping-pong, zero interior copy)
                RunPatchStage(padA0, padA1, padA2, pw, maxPad, padB0!, padB1!, padB2!, pw, maxPad, w, h, rf, sigmaMap, xBlocks,
                    Epf1Offsets, 1.65f);
                FillBordersOnly(padB0!, w, h, maxPad, pw);
                FillBordersOnly(padB1!, w, h, maxPad, pw);
                FillBordersOnly(padB2!, w, h, maxPad, pw);

                // EPF2: padB -> xyb
                RunPointStage(padB0!, padB1!, padB2!, pw, maxPad, xyb[0], xyb[1], xyb[2], w, h, rf, sigmaMap, xBlocks,
                    rf.EpfPass2SigmaScale * 1.65f);
            }
            else
            {
                // EPF1: padA -> xyb
                RunPatchStage(padA0, padA1, padA2, pw, maxPad, xyb[0], xyb[1], xyb[2], w, 0, w, h, rf, sigmaMap, xBlocks,
                    Epf1Offsets, 1.65f);
            }
        }
        finally
        {
            if (padB2 is not null) ArrayPool<float>.Shared.Return(padB2);
            if (padB1 is not null) ArrayPool<float>.Shared.Return(padB1);
            if (padB0 is not null) ArrayPool<float>.Shared.Return(padB0);
            ArrayPool<float>.Shared.Return(padA2);
            ArrayPool<float>.Shared.Return(padA1);
            ArrayPool<float>.Shared.Return(padA0);
        }
    }

    private static void FillBordersOnly(float[] buf, int w, int h, int pad, int pw)
    {
        for (int y = 0; y < h; y++)
        {
            int dstRow = (y + pad) * pw;
            for (int i = 0; i < pad; i++)
            {
                buf[dstRow + pad - 1 - i] = buf[dstRow + pad + Mirror(-1 - i, w)];
                buf[dstRow + pad + w + i] = buf[dstRow + pad + Mirror(w + i, w)];
            }
        }

        for (int i = 0; i < pad; i++)
        {
            int topSrcRow = (pad + Mirror(-1 - i, h)) * pw;
            int topDstRow = (pad - 1 - i) * pw;
            Array.Copy(buf, topSrcRow, buf, topDstRow, pw);

            int botSrcRow = (pad + Mirror(h + i, h)) * pw;
            int botDstRow = (pad + h + i) * pw;
            Array.Copy(buf, botSrcRow, buf, botDstRow, pw);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void FillMirroredPadParallel(float[][] xyb, float[] padA0, float[] padA1, float[] padA2, int w, int h, int maxPad, int pw) =>
        Parallel.For(0, 3, c => FillMirroredPad(xyb[c], c == 0 ? padA0 : (c == 1 ? padA1 : padA2), w, h, maxPad, pw));

    private static void FillMirroredPad(float[] src, float[] dst, int w, int h, int pad, int pw)
    {
        // Copy interior rows with left/right mirror borders.
        for (int y = 0; y < h; y++)
        {
            int dstRow = (y + pad) * pw;
            int srcRow = y * w;
            Array.Copy(src, srcRow, dst, dstRow + pad, w);
            for (int i = 0; i < pad; i++)
            {
                dst[dstRow + pad - 1 - i] = src[srcRow + Mirror(-1 - i, w)];
                dst[dstRow + pad + w + i] = src[srcRow + Mirror(w + i, w)];
            }
        }

        // Fill top and bottom mirror rows from already-padded interior rows.
        for (int i = 0; i < pad; i++)
        {
            int topSrcRow = (pad + Mirror(-1 - i, h)) * pw;
            int topDstRow = (pad - 1 - i) * pw;
            Array.Copy(dst, topSrcRow, dst, topDstRow, pw);

            int botSrcRow = (pad + Mirror(h + i, h)) * pw;
            int botDstRow = (pad + h + i) * pw;
            Array.Copy(dst, botSrcRow, dst, botDstRow, pw);
        }
    }

    private static void RunPatchStage(
        float[] pad0, float[] pad1, float[] pad2, int pw, int pad,
        float[] dst0, float[] dst1, float[] dst2, int dstStride, int dstPad,
        int w, int h, JxlRestorationFilter rf, float[] sigmaMap, int xBlocks,
        (int Dy, int Dx)[] offsets, float sm)
    {
        float cs0 = rf.EpfChannelScale[0];
        float cs1 = rf.EpfChannelScale[1];
        float cs2 = rf.EpfChannelScale[2];
        float bsm = sm * rf.EpfBorderSadMul;
        int yBlocks = (h + 7) >> 3;
        bool useAvx = Avx.IsSupported && Fma.IsSupported;
        bool useAvx512 = Avx512F.IsSupported;
        bool useArm = System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported;
        bool useVec128 = !useAvx512 && !useAvx && !useArm && Vector128.IsHardwareAccelerated;
        bool isEpf1 = offsets.Length == 4;
        int[] linOffsetsArr = ArrayPool<int>.Shared.Rent(offsets.Length);
        try
        {
            for (int i = 0; i < offsets.Length; i++)
                linOffsetsArr[i] = (offsets[i].Dy * pw) + offsets[i].Dx;
            int offsetCount = offsets.Length;

        if (MorionExecutionOptions.EnableIntraImageMultiThreading && w * h >= ParallelThresholdPixels && yBlocks > 1 && Environment.ProcessorCount > 1)
            RunPatchStageParallel(pad0, pad1, pad2, pw, pad, dst0, dst1, dst2, dstStride, dstPad, w, h, sigmaMap, xBlocks, yBlocks, linOffsetsArr, offsetCount, isEpf1, cs0, cs1, cs2, sm, bsm, useAvx, useAvx512, useArm, useVec128);
        else
            for (int by = 0; by < yBlocks; by++)
                RunPatchBlockRow(by, pad0, pad1, pad2, pw, pad, dst0, dst1, dst2, dstStride, dstPad, w, h, sigmaMap, xBlocks, linOffsetsArr, offsetCount, isEpf1, cs0, cs1, cs2, sm, bsm, useAvx, useAvx512, useArm, useVec128);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(linOffsetsArr);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void RunPatchStageParallel(
        float[] pad0, float[] pad1, float[] pad2, int pw, int pad, float[] dst0, float[] dst1, float[] dst2, int dstStride, int dstPad,
        int w, int h, float[] sigmaMap, int xBlocks, int yBlocks, int[] linOffsetsArr, int offsetCount, bool isEpf1,
        float cs0, float cs1, float cs2, float sm, float bsm, bool useAvx, bool useAvx512, bool useArm, bool useVec128)
    {
        int strips = Math.Min(Environment.ProcessorCount, yBlocks);
        int blocksPerStrip = JxlMath.DivCeil(yBlocks, strips);
        Parallel.For(0, strips, s =>
        {
            int b0 = s * blocksPerStrip;
            int b1 = Math.Min(yBlocks, b0 + blocksPerStrip);
            for (int by = b0; by < b1; by++)
                RunPatchBlockRow(by, pad0, pad1, pad2, pw, pad, dst0, dst1, dst2, dstStride, dstPad, w, h, sigmaMap, xBlocks, linOffsetsArr, offsetCount, isEpf1, cs0, cs1, cs2, sm, bsm, useAvx, useAvx512, useArm, useVec128);
        });
    }

    private static void RunPatchBlockRow(
        int by, float[] pad0, float[] pad1, float[] pad2, int pw, int pad, float[] dst0, float[] dst1, float[] dst2, int dstStride, int dstPad,
        int w, int h, float[] sigmaMap, int xBlocks, int[] linOffsetsArr, int offsetCount, bool isEpf1,
        float cs0, float cs1, float cs2, float sm, float bsm, bool useAvx, bool useAvx512, bool useArm, bool useVec128)
    {
        (int Dy, int Dx)[] offsets = isEpf1 ? Epf1Offsets : Epf0Offsets;
        int yStart = by << 3;
        int yEnd = Math.Min(h, yStart + 8);
        Vector256<float> vcs0 = Vector256.Create(cs0), vcs1 = Vector256.Create(cs1), vcs2 = Vector256.Create(cs2);
        Vector512<float> vcs0_512 = useAvx512 ? Vector512.Create(cs0) : default;
        Vector512<float> vcs1_512 = useAvx512 ? Vector512.Create(cs1) : default;
        Vector512<float> vcs2_512 = useAvx512 ? Vector512.Create(cs2) : default;
        ref float p0Ref = ref MemoryMarshal.GetArrayDataReference(pad0);
        ref float p1Ref = ref MemoryMarshal.GetArrayDataReference(pad1);
        ref float p2Ref = ref MemoryMarshal.GetArrayDataReference(pad2);
        ref float d0Ref = ref MemoryMarshal.GetArrayDataReference(dst0);
        ref float d1Ref = ref MemoryMarshal.GetArrayDataReference(dst1);
        ref float d2Ref = ref MemoryMarshal.GetArrayDataReference(dst2);

        for (int y = yStart; y < yEnd; y++)
        {
            bool yBorder = (y & 7) == 0 || (y & 7) == 7;
            int pRow = ((y + pad) * pw) + pad;
            int dRow = ((y + dstPad) * dstStride) + dstPad;
            int sigRow = by * xBlocks;
            for (int bx = 0; bx < xBlocks; bx++)
            {
                int x0 = bx << 3, xEnd = Math.Min(w, x0 + 8), si = sigRow + bx;
                float rowSigma = (uint)si < (uint)sigmaMap.Length ? sigmaMap[si] : EpfMinSigma - 1f;
                if (rowSigma < EpfMinSigma)
                {
                    int count = xEnd - x0;
                    Array.Copy(pad0, pRow + x0, dst0, dRow + x0, count);
                    Array.Copy(pad1, pRow + x0, dst1, dRow + x0, count);
                    Array.Copy(pad2, pRow + x0, dst2, dRow + x0, count);
                    continue;
                }
                float sMul = rowSigma * sm, bsMul = rowSigma * bsm;
                if (useAvx512 && bx + 1 < xBlocks && x0 + 16 <= w && (uint)(si + 1) < (uint)sigmaMap.Length && sigmaMap[si + 1] >= EpfMinSigma)
                {
                    float nextSigma = sigmaMap[si + 1], sMul1 = nextSigma * sm, bsMul1 = nextSigma * bsm;
                    Vector512<float> vInvSigma16 = yBorder
                        ? Vector512.Create(Vector256.Create(bsMul), Vector256.Create(bsMul1))
                        : Vector512.Create(Vector256.Create(bsMul, sMul, sMul, sMul, sMul, sMul, sMul, bsMul), Vector256.Create(bsMul1, sMul1, sMul1, sMul1, sMul1, sMul1, sMul1, bsMul1));
                    ComputePatch16Avx512(ref p0Ref, ref p1Ref, ref p2Ref, pw, pRow + x0, ref d0Ref, ref d1Ref, ref d2Ref, dRow + x0, linOffsetsArr, offsetCount, isEpf1, vcs0_512, vcs1_512, vcs2_512, vInvSigma16);
                    bx++;
                    continue;
                }
                if (useAvx && x0 + 8 <= w)
                {
                    Vector256<float> vInvSigma = yBorder ? Vector256.Create(bsMul) : Vector256.Create(bsMul, sMul, sMul, sMul, sMul, sMul, sMul, bsMul);
                    ComputePatch8Avx(ref p0Ref, ref p1Ref, ref p2Ref, pw, pRow + x0, ref d0Ref, ref d1Ref, ref d2Ref, dRow + x0, linOffsetsArr, offsetCount, isEpf1, vcs0, vcs1, vcs2, vInvSigma);
                }
                else if (useArm && x0 + 8 <= w)
                    ComputePatch8AdvSimd(ref p0Ref, ref p1Ref, ref p2Ref, pw, pRow + x0, ref d0Ref, ref d1Ref, ref d2Ref, dRow + x0, linOffsetsArr, offsetCount, cs0, cs1, cs2, yBorder, sMul, bsMul);
                else if (useVec128 && x0 + 4 <= w)
                {
                    int done = EpfComputePatchBlockVector128(ref p0Ref, ref p1Ref, ref p2Ref, pw, pRow + x0, ref d0Ref, ref d1Ref, ref d2Ref, dRow + x0, xEnd - x0, linOffsetsArr, offsetCount, cs0, cs1, cs2, yBorder, sMul, bsMul);
                    for (int x = x0 + done; x < xEnd; x++)
                        ComputePatchScalar(pad0, pad1, pad2, pw, pRow + x, dst0, dst1, dst2, dRow + x, offsets, cs0, cs1, cs2, (yBorder || (x & 7) == 0 || (x & 7) == 7) ? bsMul : sMul);
                }
                else
                    for (int x = x0; x < xEnd; x++)
                        ComputePatchScalar(pad0, pad1, pad2, pw, pRow + x, dst0, dst1, dst2, dRow + x, offsets, cs0, cs1, cs2, (yBorder || (x & 7) == 0 || (x & 7) == 7) ? bsMul : sMul);
            }
        }
    }

    private static void RunPointStage(
        float[] pad0, float[] pad1, float[] pad2, int pw, int pad,
        float[] dst0, float[] dst1, float[] dst2,
        int w, int h, JxlRestorationFilter rf, float[] sigmaMap, int xBlocks, float sm)
    {
        float cs0 = rf.EpfChannelScale[0];
        float cs1 = rf.EpfChannelScale[1];
        float cs2 = rf.EpfChannelScale[2];
        float bsm = sm * rf.EpfBorderSadMul;
        int yBlocks = (h + 7) >> 3;
        bool useAvx = Avx.IsSupported && Fma.IsSupported;
        bool useAvx512 = Avx512F.IsSupported;
        bool useArm = System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported;
        bool useVec128 = !useAvx512 && !useAvx && !useArm && Vector128.IsHardwareAccelerated;

        if (MorionExecutionOptions.EnableIntraImageMultiThreading && w * h >= ParallelThresholdPixels && yBlocks > 1 && Environment.ProcessorCount > 1)
            RunPointStageParallel(pad0, pad1, pad2, pw, pad, dst0, dst1, dst2, w, h, sigmaMap, xBlocks, yBlocks, cs0, cs1, cs2, sm, bsm, useAvx, useAvx512, useArm, useVec128);
        else
            for (int by = 0; by < yBlocks; by++)
                RunPointBlockRow(by, pad0, pad1, pad2, pw, pad, dst0, dst1, dst2, w, h, sigmaMap, xBlocks, cs0, cs1, cs2, sm, bsm, useAvx, useAvx512, useArm, useVec128);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void RunPointStageParallel(
        float[] pad0, float[] pad1, float[] pad2, int pw, int pad, float[] dst0, float[] dst1, float[] dst2,
        int w, int h, float[] sigmaMap, int xBlocks, int yBlocks,
        float cs0, float cs1, float cs2, float sm, float bsm, bool useAvx, bool useAvx512, bool useArm, bool useVec128)
    {
        int strips = Math.Min(Environment.ProcessorCount, yBlocks);
        int blocksPerStrip = JxlMath.DivCeil(yBlocks, strips);
        Parallel.For(0, strips, s =>
        {
            int b0 = s * blocksPerStrip;
            int b1 = Math.Min(yBlocks, b0 + blocksPerStrip);
            for (int by = b0; by < b1; by++)
                RunPointBlockRow(by, pad0, pad1, pad2, pw, pad, dst0, dst1, dst2, w, h, sigmaMap, xBlocks, cs0, cs1, cs2, sm, bsm, useAvx, useAvx512, useArm, useVec128);
        });
    }

    private static void RunPointBlockRow(
        int by, float[] pad0, float[] pad1, float[] pad2, int pw, int pad, float[] dst0, float[] dst1, float[] dst2,
        int w, int h, float[] sigmaMap, int xBlocks,
        float cs0, float cs1, float cs2, float sm, float bsm, bool useAvx, bool useAvx512, bool useArm, bool useVec128)
    {
        int yStart = by << 3, yEnd = Math.Min(h, yStart + 8);
        Vector256<float> vcs0 = Vector256.Create(cs0), vcs1 = Vector256.Create(cs1), vcs2 = Vector256.Create(cs2);
        Vector512<float> vcs0_512 = useAvx512 ? Vector512.Create(cs0) : default;
        Vector512<float> vcs1_512 = useAvx512 ? Vector512.Create(cs1) : default;
        Vector512<float> vcs2_512 = useAvx512 ? Vector512.Create(cs2) : default;
        ref float p0Ref = ref MemoryMarshal.GetArrayDataReference(pad0);
        ref float p1Ref = ref MemoryMarshal.GetArrayDataReference(pad1);
        ref float p2Ref = ref MemoryMarshal.GetArrayDataReference(pad2);
        ref float d0Ref = ref MemoryMarshal.GetArrayDataReference(dst0);
        ref float d1Ref = ref MemoryMarshal.GetArrayDataReference(dst1);
        ref float d2Ref = ref MemoryMarshal.GetArrayDataReference(dst2);

        for (int y = yStart; y < yEnd; y++)
        {
            bool yBorder = (y & 7) == 0 || (y & 7) == 7;
            int pRow = ((y + pad) * pw) + pad, dRow = y * w, sigRow = by * xBlocks;
            for (int bx = 0; bx < xBlocks; bx++)
            {
                int x0 = bx << 3, xEnd = Math.Min(w, x0 + 8), si = sigRow + bx;
                float rowSigma = (uint)si < (uint)sigmaMap.Length ? sigmaMap[si] : EpfMinSigma - 1f;
                if (rowSigma < EpfMinSigma)
                {
                    int count = xEnd - x0;
                    Array.Copy(pad0, pRow + x0, dst0, dRow + x0, count);
                    Array.Copy(pad1, pRow + x0, dst1, dRow + x0, count);
                    Array.Copy(pad2, pRow + x0, dst2, dRow + x0, count);
                    continue;
                }
                float sMul = rowSigma * sm, bsMul = rowSigma * bsm;
                if (useAvx512 && bx + 1 < xBlocks && x0 + 16 <= w && (uint)(si + 1) < (uint)sigmaMap.Length && sigmaMap[si + 1] >= EpfMinSigma)
                {
                    float nextSigma = sigmaMap[si + 1], sMul1 = nextSigma * sm, bsMul1 = nextSigma * bsm;
                    Vector512<float> vInvSigma16 = yBorder
                        ? Vector512.Create(Vector256.Create(bsMul), Vector256.Create(bsMul1))
                        : Vector512.Create(Vector256.Create(bsMul, sMul, sMul, sMul, sMul, sMul, sMul, bsMul), Vector256.Create(bsMul1, sMul1, sMul1, sMul1, sMul1, sMul1, sMul1, bsMul1));
                    ComputePoint16Avx512(ref p0Ref, ref p1Ref, ref p2Ref, pw, pRow + x0, ref d0Ref, ref d1Ref, ref d2Ref, dRow + x0, vcs0_512, vcs1_512, vcs2_512, vInvSigma16);
                    bx++;
                    continue;
                }
                if (useAvx && x0 + 8 <= w)
                {
                    Vector256<float> vInvSigma = yBorder ? Vector256.Create(bsMul) : Vector256.Create(bsMul, sMul, sMul, sMul, sMul, sMul, sMul, bsMul);
                    ComputePoint8Avx(ref p0Ref, ref p1Ref, ref p2Ref, pw, pRow + x0, ref d0Ref, ref d1Ref, ref d2Ref, dRow + x0, vcs0, vcs1, vcs2, vInvSigma);
                }
                else if (useArm && x0 + 8 <= w)
                    ComputePoint8AdvSimd(ref p0Ref, ref p1Ref, ref p2Ref, pw, pRow + x0, ref d0Ref, ref d1Ref, ref d2Ref, dRow + x0, cs0, cs1, cs2, yBorder, sMul, bsMul);
                else if (useVec128 && x0 + 4 <= w)
                {
                    int done = EpfComputePointBlockVector128(ref p0Ref, ref p1Ref, ref p2Ref, pw, pRow + x0, ref d0Ref, ref d1Ref, ref d2Ref, dRow + x0, xEnd - x0, cs0, cs1, cs2, yBorder, sMul, bsMul);
                    for (int x = x0 + done; x < xEnd; x++)
                        ComputePointScalar(pad0, pad1, pad2, pw, pRow + x, dst0, dst1, dst2, dRow + x, cs0, cs1, cs2, (yBorder || (x & 7) == 0 || (x & 7) == 7) ? bsMul : sMul);
                }
                else
                    for (int x = x0; x < xEnd; x++)
                        ComputePointScalar(pad0, pad1, pad2, pw, pRow + x, dst0, dst1, dst2, dRow + x, cs0, cs1, cs2, (yBorder || (x & 7) == 0 || (x & 7) == 7) ? bsMul : sMul);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputePatch8Avx(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, int pw, int pIdx,
        ref float d0Ref, ref float d1Ref, ref float d2Ref, int dIdx,
        int[] linOffsets, int offsetCount, bool isEpf1,
        Vector256<float> vcs0, Vector256<float> vcs1, Vector256<float> vcs2,
        Vector256<float> vInvSigma)
    {
        nuint ui = (nuint)pIdx;
        Vector256<float> acc0 = Vector256.LoadUnsafe(ref p0Ref, ui);
        Vector256<float> acc1 = Vector256.LoadUnsafe(ref p1Ref, ui);
        Vector256<float> acc2 = Vector256.LoadUnsafe(ref p2Ref, ui);
        Vector256<float> wSum = VOne;

        Vector256<float> r0c = acc0, r1c = acc1, r2c = acc2;
        nuint oT = (nuint)(pIdx - pw), oB = (nuint)(pIdx + pw), oL = (nuint)(pIdx - 1), oR = (nuint)(pIdx + 1);
        Vector256<float> r0t = Vector256.LoadUnsafe(ref p0Ref, oT);
        Vector256<float> r0b = Vector256.LoadUnsafe(ref p0Ref, oB);
        Vector256<float> r0l = Vector256.LoadUnsafe(ref p0Ref, oL);
        Vector256<float> r0r = Vector256.LoadUnsafe(ref p0Ref, oR);

        Vector256<float> r1t = Vector256.LoadUnsafe(ref p1Ref, oT);
        Vector256<float> r1b = Vector256.LoadUnsafe(ref p1Ref, oB);
        Vector256<float> r1l = Vector256.LoadUnsafe(ref p1Ref, oL);
        Vector256<float> r1r = Vector256.LoadUnsafe(ref p1Ref, oR);

        Vector256<float> r2t = Vector256.LoadUnsafe(ref p2Ref, oT);
        Vector256<float> r2b = Vector256.LoadUnsafe(ref p2Ref, oB);
        Vector256<float> r2l = Vector256.LoadUnsafe(ref p2Ref, oL);
        Vector256<float> r2r = Vector256.LoadUnsafe(ref p2Ref, oR);

        if (isEpf1)
        {
            AccumulatePatchTap8(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx - pw,
                r0c, r0t, r0l, r0b, r0r, r1c, r1t, r1l, r1b, r1r, r2c, r2t, r2l, r2b, r2r,
                vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
            AccumulatePatchTap8(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx - 1,
                r0c, r0t, r0l, r0b, r0r, r1c, r1t, r1l, r1b, r1r, r2c, r2t, r2l, r2b, r2r,
                vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
            AccumulatePatchTap8(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx + 1,
                r0c, r0t, r0l, r0b, r0r, r1c, r1t, r1l, r1b, r1r, r2c, r2t, r2l, r2b, r2r,
                vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
            AccumulatePatchTap8(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx + pw,
                r0c, r0t, r0l, r0b, r0r, r1c, r1t, r1l, r1b, r1r, r2c, r2t, r2l, r2b, r2r,
                vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
        }
        else
        {
            for (int i = 0; i < offsetCount; i++)
            {
                AccumulatePatchTap8(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx + linOffsets[i],
                    r0c, r0t, r0l, r0b, r0r, r1c, r1t, r1l, r1b, r1r, r2c, r2t, r2l, r2b, r2r,
                    vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
            }
        }

        Vector256<float> invW = VOne / wSum;
        nuint di = (nuint)dIdx;
        (acc0 * invW).StoreUnsafe(ref d0Ref, di);
        (acc1 * invW).StoreUnsafe(ref d1Ref, di);
        (acc2 * invW).StoreUnsafe(ref d2Ref, di);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulatePatchTap8(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, int pw, int nIdx,
        Vector256<float> r0c, Vector256<float> r0t, Vector256<float> r0l, Vector256<float> r0b, Vector256<float> r0r,
        Vector256<float> r1c, Vector256<float> r1t, Vector256<float> r1l, Vector256<float> r1b, Vector256<float> r1r,
        Vector256<float> r2c, Vector256<float> r2t, Vector256<float> r2l, Vector256<float> r2b, Vector256<float> r2r,
        Vector256<float> vcs0, Vector256<float> vcs1, Vector256<float> vcs2, Vector256<float> vInvSigma,
        ref Vector256<float> wSum, ref Vector256<float> acc0, ref Vector256<float> acc1, ref Vector256<float> acc2)
    {
        nuint ni = (nuint)nIdx;
        nuint nT = (nuint)(nIdx - pw), nB = (nuint)(nIdx + pw), nL = (nuint)(nIdx - 1), nR = (nuint)(nIdx + 1);

        Vector256<float> n0c = Vector256.LoadUnsafe(ref p0Ref, ni);
        Vector256<float> sad0 = Avx.And(r0c - n0c, VAbsMask)
            + Avx.And(r0t - Vector256.LoadUnsafe(ref p0Ref, nT), VAbsMask)
            + Avx.And(r0l - Vector256.LoadUnsafe(ref p0Ref, nL), VAbsMask)
            + Avx.And(r0b - Vector256.LoadUnsafe(ref p0Ref, nB), VAbsMask)
            + Avx.And(r0r - Vector256.LoadUnsafe(ref p0Ref, nR), VAbsMask);

        Vector256<float> n1c = Vector256.LoadUnsafe(ref p1Ref, ni);
        Vector256<float> sad1 = Avx.And(r1c - n1c, VAbsMask)
            + Avx.And(r1t - Vector256.LoadUnsafe(ref p1Ref, nT), VAbsMask)
            + Avx.And(r1l - Vector256.LoadUnsafe(ref p1Ref, nL), VAbsMask)
            + Avx.And(r1b - Vector256.LoadUnsafe(ref p1Ref, nB), VAbsMask)
            + Avx.And(r1r - Vector256.LoadUnsafe(ref p1Ref, nR), VAbsMask);

        Vector256<float> n2c = Vector256.LoadUnsafe(ref p2Ref, ni);
        Vector256<float> sad2 = Avx.And(r2c - n2c, VAbsMask)
            + Avx.And(r2t - Vector256.LoadUnsafe(ref p2Ref, nT), VAbsMask)
            + Avx.And(r2l - Vector256.LoadUnsafe(ref p2Ref, nL), VAbsMask)
            + Avx.And(r2b - Vector256.LoadUnsafe(ref p2Ref, nB), VAbsMask)
            + Avx.And(r2r - Vector256.LoadUnsafe(ref p2Ref, nR), VAbsMask);

        Vector256<float> sad = Fma.MultiplyAdd(sad2, vcs2, Fma.MultiplyAdd(sad1, vcs1, sad0 * vcs0));
        Vector256<float> wt = Avx.Max(VZero, Fma.MultiplyAdd(sad, vInvSigma, VOne));
        wSum += wt;
        acc0 = Fma.MultiplyAdd(wt, n0c, acc0);
        acc1 = Fma.MultiplyAdd(wt, n1c, acc1);
        acc2 = Fma.MultiplyAdd(wt, n2c, acc2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputePoint8Avx(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, int pw, int pIdx,
        ref float d0Ref, ref float d1Ref, ref float d2Ref, int dIdx,
        Vector256<float> vcs0, Vector256<float> vcs1, Vector256<float> vcs2,
        Vector256<float> vInvSigma)
    {
        nuint ui = (nuint)pIdx;
        Vector256<float> xcc = Vector256.LoadUnsafe(ref p0Ref, ui);
        Vector256<float> ycc = Vector256.LoadUnsafe(ref p1Ref, ui);
        Vector256<float> bcc = Vector256.LoadUnsafe(ref p2Ref, ui);
        Vector256<float> acc0 = xcc, acc1 = ycc, acc2 = bcc;
        Vector256<float> wSum = VOne;

        AccumulatePointTap8(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx - pw), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
        AccumulatePointTap8(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx - 1), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
        AccumulatePointTap8(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx + 1), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
        AccumulatePointTap8(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx + pw), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);

        Vector256<float> invW = VOne / wSum;
        nuint di = (nuint)dIdx;
        (acc0 * invW).StoreUnsafe(ref d0Ref, di);
        (acc1 * invW).StoreUnsafe(ref d1Ref, di);
        (acc2 * invW).StoreUnsafe(ref d2Ref, di);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulatePointTap8(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, nuint ni,
        Vector256<float> xcc, Vector256<float> ycc, Vector256<float> bcc,
        Vector256<float> vcs0, Vector256<float> vcs1, Vector256<float> vcs2, Vector256<float> vInvSigma,
        ref Vector256<float> wSum, ref Vector256<float> acc0, ref Vector256<float> acc1, ref Vector256<float> acc2)
    {
        Vector256<float> cx = Vector256.LoadUnsafe(ref p0Ref, ni);
        Vector256<float> cy = Vector256.LoadUnsafe(ref p1Ref, ni);
        Vector256<float> cb = Vector256.LoadUnsafe(ref p2Ref, ni);
        Vector256<float> sad = Fma.MultiplyAdd(
            Avx.And(cb - bcc, VAbsMask), vcs2,
            Fma.MultiplyAdd(Avx.And(cy - ycc, VAbsMask), vcs1, Avx.And(cx - xcc, VAbsMask) * vcs0));
        Vector256<float> wt = Avx.Max(VZero, Fma.MultiplyAdd(sad, vInvSigma, VOne));
        wSum += wt;
        acc0 = Fma.MultiplyAdd(wt, cx, acc0);
        acc1 = Fma.MultiplyAdd(wt, cy, acc1);
        acc2 = Fma.MultiplyAdd(wt, cb, acc2);
    }

    private static void ComputePatchScalar(
        float[] pad0, float[] pad1, float[] pad2, int pw, int pIdx,
        float[] dst0, float[] dst1, float[] dst2, int dIdx,
        (int Dy, int Dx)[] offsets, float cs0, float cs1, float cs2, float invSigma)
    {
        float wSum = 1f;
        float acc0 = pad0[pIdx], acc1 = pad1[pIdx], acc2 = pad2[pIdx];

        for (int i = 0; i < offsets.Length; i++)
        {
            int nIdx = pIdx + (offsets[i].Dy * pw) + offsets[i].Dx;
            float sad0 = 0f, sad1 = 0f, sad2 = 0f;
            for (int j = 0; j < PlusPatchOffsets.Length; j++)
            {
                int off = (PlusPatchOffsets[j].Dy * pw) + PlusPatchOffsets[j].Dx;
                int ri = pIdx + off;
                int ci = nIdx + off;
                sad0 += MathF.Abs(pad0[ri] - pad0[ci]);
                sad1 += MathF.Abs(pad1[ri] - pad1[ci]);
                sad2 += MathF.Abs(pad2[ri] - pad2[ci]);
            }
            float sad = MathF.FusedMultiplyAdd(sad2, cs2, MathF.FusedMultiplyAdd(sad1, cs1, sad0 * cs0));
            float wt = MathF.Max(0f, MathF.FusedMultiplyAdd(sad, invSigma, 1f));
            wSum += wt;
            acc0 = MathF.FusedMultiplyAdd(wt, pad0[nIdx], acc0);
            acc1 = MathF.FusedMultiplyAdd(wt, pad1[nIdx], acc1);
            acc2 = MathF.FusedMultiplyAdd(wt, pad2[nIdx], acc2);
        }

        float invW = 1f / wSum;
        dst0[dIdx] = acc0 * invW;
        dst1[dIdx] = acc1 * invW;
        dst2[dIdx] = acc2 * invW;
    }

    private static void ComputePointScalar(
        float[] pad0, float[] pad1, float[] pad2, int pw, int pIdx,
        float[] dst0, float[] dst1, float[] dst2, int dIdx,
        float cs0, float cs1, float cs2, float invSigma)
    {
        float xcc = pad0[pIdx], ycc = pad1[pIdx], bcc = pad2[pIdx];
        float wSum = 1f;
        float acc0 = xcc, acc1 = ycc, acc2 = bcc;

        for (int i = 0; i < Epf1Offsets.Length; i++)
        {
            int nIdx = pIdx + (Epf1Offsets[i].Dy * pw) + Epf1Offsets[i].Dx;
            float cx = pad0[nIdx], cy = pad1[nIdx], cb = pad2[nIdx];
            float sad = MathF.FusedMultiplyAdd(
                MathF.Abs(cb - bcc), cs2,
                MathF.FusedMultiplyAdd(MathF.Abs(cy - ycc), cs1, MathF.Abs(cx - xcc) * cs0));
            float wt = MathF.Max(0f, MathF.FusedMultiplyAdd(sad, invSigma, 1f));
            wSum += wt;
            acc0 = MathF.FusedMultiplyAdd(wt, cx, acc0);
            acc1 = MathF.FusedMultiplyAdd(wt, cy, acc1);
            acc2 = MathF.FusedMultiplyAdd(wt, cb, acc2);
        }

        float invW = 1f / wSum;
        dst0[dIdx] = acc0 * invW;
        dst1[dIdx] = acc1 * invW;
        dst2[dIdx] = acc2 * invW;
    }
}
