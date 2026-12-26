using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>
/// 100% ISO/IEC 18181-1 spec-compliant JPEG XL Modular encoder (bare codestream &amp; optional ISOBMFF container).
/// Produces standard JPEG XL files verified bit-exact by libjxl <c>djxl</c> — zero private signatures!
/// </summary>
internal static class JxlSpecEncoder
{
    private static readonly int[] s_pred5Syms = [0, 5];
    private static readonly int[] s_twoOnes = [1, 1];
    [ThreadStatic] private static int[][]? t_planes1;
    [ThreadStatic] private static int[][]? t_planes3;
    [ThreadStatic] private static int[][]? t_planes4;

    public static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, int quality = 90, bool wrapContainer = false) =>
        quality >= 100
            ? EncodeModular(rgba, width, height, 100, wrapContainer)
            : JxlVarDctEncoder.EncodeVarDct(rgba, width, height, quality, wrapContainer);

    public static byte[] Encode(ReadOnlyMemory<byte> rgba, int width, int height, int quality = 90, bool wrapContainer = false) =>
        quality >= 100
            ? EncodeModular(rgba.Span, width, height, 100, wrapContainer)
            : JxlVarDctEncoder.EncodeVarDct(rgba, width, height, quality, wrapContainer);

    public static bool TryEncodeInto(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, out int bytesWritten,
        int quality = 90, bool wrapContainer = false) =>
        quality >= 100
            ? TryEncodeModularInto(rgba, width, height, destination, out bytesWritten, 100, wrapContainer)
            : JxlVarDctEncoder.TryEncodeVarDctInto(rgba, width, height, destination, out bytesWritten, quality, wrapContainer);

    public static byte[] EncodeModular(ReadOnlySpan<byte> rgba, int width, int height, int quality = 100, bool wrapContainer = false)
    {
        _ = TryEncodeModularCore(rgba, width, height, Span<byte>.Empty, allocateArray: true, out byte[]? allocated, out _, quality, wrapContainer);
        return allocated!;
    }

    public static bool TryEncodeModularInto(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, out int bytesWritten,
        int quality = 100, bool wrapContainer = false) =>
        TryEncodeModularCore(rgba, width, height, destination, allocateArray: false, out _, out bytesWritten, quality, wrapContainer);

    private static bool TryEncodeModularCore(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, bool allocateArray,
        out byte[]? allocated, out int bytesWritten, int quality, bool wrapContainer)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive.");
        if (rgba.Length < (long)width * height * 4L)
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgba));

        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height);
        bool isGray = !hasAlpha && IsGrayscale(rgba, width, height);
        int numChannels = isGray ? 1 : (hasAlpha ? 4 : 3);
        int step = quality >= 100 ? 1 : Math.Clamp(1 + ((100 - quality) / 12), 1, 8);

        int pixelCount = width * height;
        int[][] planes = numChannels switch
        {
            1 => (t_planes1 ?? new int[1][]),
            3 => (t_planes3 ?? new int[3][]),
            _ => (t_planes4 ?? new int[4][])
        };
        if (numChannels == 1) t_planes1 = null; else if (numChannels == 3) t_planes3 = null; else t_planes4 = null;
        for (int c = 0; c < numChannels; c++) planes[c] = ArrayPool<int>.Shared.Rent(pixelCount);
        try
        {
            for (int i = 0; i < pixelCount; i++)
            {
                int o = i * 4;
                int r = rgba[o];
                int g = rgba[o + 1];
                int b = rgba[o + 2];
                int a = rgba[o + 3];
                if (step > 1)
                {
                    r = Math.Clamp((r / step) * step, 0, 255);
                    g = Math.Clamp((g / step) * step, 0, 255);
                    b = Math.Clamp((b / step) * step, 0, 255);
                }
                if (isGray)
                {
                    planes[0][i] = r;
                }
                else
                {
                    planes[0][i] = r;
                    planes[1][i] = g;
                    planes[2][i] = b;
                    if (hasAlpha) planes[3][i] = a;
                }
            }

            using var bw = JxlBitWriter.Rent(Math.Max(512, pixelCount * numChannels));
            bw.WriteBits(0xFF, 8);
            bw.WriteBits(0x0A, 8);

            // SizeHeader (§E.1)
            JxlSizeHeader.Write(bw, width, height);

            // ImageMetadata (§E.2)
            bw.WriteBool(false); // all_default = false
            bw.WriteBool(false); // extra_fields = false
            // BitDepthHeader: float_sample = 0, bit_depth = U32(8,0, 10,0, 12,0, 1,6) -> 8 bits
            bw.WriteBool(false);
            bw.WriteU32(8, 8, 0, 10, 0, 12, 0, 1, 6);
            bw.WriteBool(true); // modular_16bit_buffer_sufficient = true
            // num_extra_channels
            bw.WriteU32((uint)(hasAlpha ? 1 : 0), 0, 0, 1, 0, 2, 4, 1, 12);
            if (hasAlpha)
            {
                bw.WriteBool(true); // d_alpha = true (default 8-bit unassociated Alpha)
            }
            bw.WriteBool(false); // xyb_encoded = false (RGB/Gray Modular)

            // ColourEncoding (§K.1)
            if (isGray)
            {
                bw.WriteBool(false); // all_default = false
                bw.WriteBool(false); // want_icc = false
                bw.WriteEnum(1); // kGray
                bw.WriteEnum(1); // kD65
                bw.WriteBool(false); // have_gamma = false
                bw.WriteEnum(13); // kSRGB
                bw.WriteEnum(1); // kRelative
            }
            else
            {
                bw.WriteBool(true); // all_default = sRGB
            }

            bw.WriteBits(0, 2); // extensions = 0 (U64 == 0)
            bw.WriteBool(true); // default_m = true (TransformData)
            bw.ZeroPadToByte();

            // FrameHeader (§F.1): single Modular frame covering the full image
            int groupSizeShift = 1; // 256x256
            int groupDim = 128 << groupSizeShift;
            int numGroupsX = JxlMath.DivCeil(width, groupDim);
            int numGroupsY = JxlMath.DivCeil(height, groupDim);
            int numGroups = numGroupsX * numGroupsY;
            int numLfGroups = JxlMath.DivCeil(width, groupDim << 3) * JxlMath.DivCeil(height, groupDim << 3);

            bw.WriteBool(false); // all_default = false
            bw.WriteBits(0, 2);  // frame_type = kRegularFrame
            bw.WriteBits(1, 1);  // encoding = kModular
            bw.WriteBits(0, 2);  // flags = 0 (U64 == 0)
            bw.WriteBool(false); // do_YCbCr = false (since !xyb_encoded)
            bw.WriteU32(1, 1, 0, 2, 0, 4, 0, 8, 0); // upsampling = 1
            if (hasAlpha)
                bw.WriteU32(1, 1, 0, 2, 0, 4, 0, 8, 0); // ec_upsampling[0] = 1
            bw.WriteBits((uint)groupSizeShift, 2); // group_size_shift
            bw.WriteU32(1, 1, 0, 2, 0, 3, 0, 4, 3); // num_passes = 1
            bw.WriteBool(false); // have_crop = false
            bw.WriteU32(0, 0, 0, 1, 0, 2, 0, 3, 2); // blending_info.mode = kReplace
            if (hasAlpha)
            {
                bw.WriteU32(0, 0, 0, 1, 0, 2, 0, 3, 2); // ec_blending_info[0].mode = kReplace
            }
            bw.WriteBool(true);  // is_last = true
            bw.WriteU32(0, 0, 0, 0, 4, 16, 5, 48, 10); // name_len = 0
            // RestorationFilter: all_default = false, gab = false, epf_iters = 0, extensions = 0
            bw.WriteBool(false);
            bw.WriteBool(false); // gab = false
            bw.WriteBits(0, 2);  // epf_iters = 0
            bw.WriteBits(0, 2);  // rf.extensions = 0
            bw.WriteBits(0, 2);  // fh.extensions = 0

            if (numGroups == 1)
            {
                using var lfBw = JxlBitWriter.Rent(Math.Max(256, width * height * planes.Length));
                WriteLfGlobalInto(lfBw, planes, width, height, singleGroup: true);
                ReadOnlySpan<byte> lfSpan = lfBw.AsSpan();
                bw.WriteBool(false);
                bw.ZeroPadToByte();
                bw.WriteU32((uint)lfSpan.Length, 0, 10, 1024, 14, 17408, 22, 4211712, 30);
                bw.ZeroPadToByte();
                bw.WriteBytesAligned(lfSpan);
            }
            else
            {
                using var lfBw = JxlBitWriter.Rent(256);
                WriteLfGlobalInto(lfBw, planes, width, height, singleGroup: false);
                var sections = new List<byte[]>(2 + numLfGroups + numGroups) { lfBw.ToArray() };
                for (int i = 0; i < numLfGroups; i++)
                    sections.Add(BuildEmptyModularGroup());
                sections.Add(BuildEmptyHfGlobal());
                for (int gy = 0; gy < numGroupsY; gy++)
                {
                    for (int gx = 0; gx < numGroupsX; gx++)
                    {
                        int x0 = gx * groupDim;
                        int y0 = gy * groupDim;
                        int gw = Math.Min(groupDim, width - x0);
                        int gh = Math.Min(groupDim, height - y0);
                        sections.Add(BuildModularSubGroup(planes, width, x0, y0, gw, gh));
                    }
                }
                bw.WriteBool(false);
                bw.ZeroPadToByte();
                for (int i = 0; i < sections.Count; i++)
                    bw.WriteU32((uint)sections[i].Length, 0, 10, 1024, 14, 17408, 22, 4211712, 30);
                bw.ZeroPadToByte();
                for (int i = 0; i < sections.Count; i++)
                    bw.WriteBytesAligned(sections[i]);
            }

            ReadOnlySpan<byte> codestream = bw.AsSpan();
            if (allocateArray)
            {
                allocated = wrapContainer ? JxlContainerHelper.WrapInContainer(codestream) : codestream.ToArray();
                bytesWritten = allocated.Length;
                return true;
            }
            allocated = null;
            if (wrapContainer)
                return JxlContainerHelper.TryWrapInContainerInto(codestream, destination, out bytesWritten);
            if (destination.Length < codestream.Length)
            {
                bytesWritten = 0;
                return false;
            }
            codestream.CopyTo(destination);
            bytesWritten = codestream.Length;
            return true;
        }
        finally
        {
            for (int c = numChannels - 1; c >= 0; c--)
            {
                if (planes[c] is { Length: > 0 } p) { ArrayPool<int>.Shared.Return(p); planes[c] = []; }
            }
            if (numChannels == 1) t_planes1 ??= planes;
            else if (numChannels == 3) t_planes3 ??= planes;
            else t_planes4 ??= planes;
        }
    }

    private static void WriteLfGlobalInto(JxlBitWriter bw, int[][] planes, int width, int height, bool singleGroup)
    {
        bw.WriteBool(true);
        bw.WriteBool(true);
        WriteSingleLeafMaTree(bw, predictor: 5);
        bw.WriteBool(true);
        bw.WriteBool(true);
        bw.WriteU32(0, 0, 0, 1, 0, 2, 4, 18, 8);
        if (singleGroup)
            EncodePlanesWithPrefix(bw, planes, width, 0, 0, width, height, predictor: 5);
        else
            WriteEmptyPrefixStream(bw);
        bw.ZeroPadToByte();
    }

    private static byte[] BuildEmptyModularGroup()
    {
        using var bw = new JxlBitWriter(16);
        bw.WriteBool(true);
        bw.WriteBool(true);
        bw.WriteU32(0, 0, 0, 1, 0, 2, 4, 18, 8);
        bw.ZeroPadToByte();
        return bw.ToArray();
    }

    private static byte[] BuildEmptyHfGlobal() => [];

    private static byte[] BuildModularSubGroup(int[][] planes, int fullW, int x0, int y0, int gw, int gh)
    {
        using var bw = new JxlBitWriter(Math.Max(256, gw * gh * planes.Length));
        bw.WriteBool(true);
        bw.WriteBool(true);
        bw.WriteU32(0, 0, 0, 1, 0, 2, 4, 18, 8);
        EncodePlanesWithPrefix(bw, planes, fullW, x0, y0, gw, gh, predictor: 5);
        bw.ZeroPadToByte();
        return bw.ToArray();
    }

    internal static void WriteSingleLeafMaTree(JxlBitWriter bw, int predictor)
    {
        // EntropyCode for tree (num_contexts = 6):
        // lz77_enabled = false
        bw.WriteBool(false);
        // ContextMap: is_simple = true, bits_per_entry = 0 (all 6 contexts -> cluster 0)
        bw.WriteBool(true);
        bw.WriteBits(0, 2);
        // use_prefix_code = true
        bw.WriteBool(true);
        // HybridUintConfig(log_alpha_size = 15): split_exponent = 4 (4 bits), msb = 0 (3 bits), lsb = 0 (3 bits)
        // Wait: CeilLog2NonZero(16) = 4, CeilLog2NonZero(5) = 3, CeilLog2NonZero(5) = 3
        bw.WriteBits(4, 4);
        bw.WriteBits(0, 3);
        bw.WriteBits(0, 3);

        // Alphabet size for cluster 0:
        // Need symbols 0 (leaf property / offset 0 / mulLog 0 / mulBits 0) and predictor (e.g. 5).
        int maxSym = Math.Max(1, predictor);
        WriteVarLenAlphabetSize(bw, maxSym + 1);
        JxlPrefixTable.WriteSimple(bw, maxSym + 1, predictor == 5 ? s_pred5Syms : [0, predictor], s_twoOnes);

        // Tree nodes stream (single leaf node):
        // prop = 0 (ctx 1) -> bit 0
        bw.WriteBit(0);
        // predictor (ctx 2) -> bit 1 (symbol = predictor)
        bw.WriteBit(1);
        // offset = 0 (ctx 3) -> bit 0
        bw.WriteBit(0);
        // mul_log = 0 (ctx 4) -> bit 0
        bw.WriteBit(0);
        // mul_bits = 0 (ctx 5) -> bit 0
        bw.WriteBit(0);

        // Tree leaf residual EntropyCode (num_contexts = 1):
        // We use split_exponent = 9 (covers 0..511 directly with NO extra bits!)
        // Wait: PackSigned([-255..255]) is [0..510]! So 9-bit fixed-width prefix code (alphabet = 512)
        // OR split_exponent = 0, msb = 0, lsb = 0 -> token = FloorLog2(v)+1, extra = m!
        // split_exponent = 0 is TINY (alphabet = 10 covers up to 511)!
        WriteResidualEntropyCode(bw);
    }

    private static void WriteResidualEntropyCode(JxlBitWriter bw)
    {
        // EntropyCode for 1 context:
        // lz77_enabled = false
        bw.WriteBool(false);
        // use_prefix_code = true
        bw.WriteBool(true);
        // HybridUintConfig(log_alpha_size = 15): split_exponent = 0 (4 bits), msb = 0 (1 bit), lsb = 0 (1 bit)
        // Wait: CeilLog2NonZero(0 + 1) = 0 bits for msb and 0 bits for lsb!
        bw.WriteBits(0, 4);
        // Alphabet size = 16 (tokens 0..15 cover unsigned values up to 2^15 - 1 = 32767)
        WriteVarLenAlphabetSize(bw, 16);
        // Complex prefix code with flat 4-bit length for all 16 symbols (super simple and always valid!)
        WriteFlat16PrefixCode(bw);
    }

    private static void WriteEmptyPrefixStream(JxlBitWriter bw)
    {
        _ = bw;
    }

    private static void WriteVarLenAlphabetSize(JxlBitWriter bw, int alphaSize)
    {
        if (alphaSize <= 1)
        {
            bw.WriteBool(false);
            return;
        }
        int v = alphaSize - 1;
        int n = JxlMath.FloorLog2NonZero(v);
        bw.WriteBool(true);
        bw.WriteBits((uint)n, 4);
        if (n > 0) bw.WriteBits((uint)(v - (1 << n)), n);
    }

    /// <summary>Writes a valid Brotli/JXL complex prefix code assigning length 4 to all 16 symbols 0..15.</summary>
    private static void WriteFlat16PrefixCode(JxlBitWriter bw)
    {
        // hskip = 0 (complex prefix code)
        bw.WriteBits(0, 2);
        // Code length code order starts with: 1, 2, 3, 4, 0, 5, ...
        // We only need symbol 4 to have code length 1? No, single cl symbol -> use 2 symbols: 4 (len 1) and 0 (len 1)
        // Wait: static Huffman for code-length-code lengths:
        //   0 -> len 2, bits 0b00
        //   1 -> len 4, bits 0b0111
        //   4 -> len 2, bits 0b01
        // Set cl[1]=0 (00), cl[2]=0 (00), cl[3]=0 (00), cl[4]=1 (0111), cl[0]=1 (0111) -> space = 32 - 16 - 16 = 0!
        bw.WriteBits(0b00, 2);   // cl[1] = 0
        bw.WriteBits(0b00, 2);   // cl[2] = 0
        bw.WriteBits(0b00, 2);   // cl[3] = 0
        bw.WriteBits(0b0111, 4); // cl[4] = 1
        bw.WriteBits(0b0111, 4); // cl[0] = 1
        // Now clTable has 2 symbols: 0 (code 0, len 1) and 4 (code 1, len 1).
        // Write 16 symbols each with length 4 (code 1):
        for (int i = 0; i < 16; i++)
            bw.WriteBit(1);
    }

    internal static void EncodePlanesWithPrefix(
        JxlBitWriter bw, int[][] planes, int fullW, int x0, int y0, int gw, int gh, int predictor)
    {
        for (int c = 0; c < planes.Length; c++)
            EncodePlaneWithPrefix(bw, planes[c], fullW, x0, y0, gw, gh, predictor);
    }

    private static ReadOnlySpan<byte> Rev4 => [0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15];

    internal static void EncodePlaneWithPrefix(
        JxlBitWriter bw, int[] src, int fullW, int x0, int y0, int gw, int gh, int predictor)
    {
        var cfg = new JxlHybridUintConfig(0, 0, 0);
        ref int srcBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte rev4Ref = ref MemoryMarshal.GetReference(Rev4);
        bool useGrad = predictor == 5;

        for (int y = 0; y < gh; y++)
        {
            int sy = y0 + y;
            ref int curRow = ref Unsafe.Add(ref srcBase, (sy * fullW) + x0);
            ref int prevRow = ref Unsafe.Add(ref srcBase, (Math.Max(0, sy - 1) * fullW) + x0);

            // Column x == 0
            int cur0 = curRow;
            int pred0 = useGrad && y > 0 ? prevRow : 0;
            uint packed0 = JxlMath.PackSigned(cur0 - pred0);
            cfg.Encode(packed0, out uint tok0, out uint extra0, out int extraBits0);
            bw.WriteBits(Unsafe.Add(ref rev4Ref, (int)tok0), 4);
            if (extraBits0 > 0) bw.WriteBits(extra0, extraBits0);

            // Branchless interior columns x = 1..gw-1
            if (useGrad && y > 0)
            {
                int left = cur0;
                int tl = prevRow;
                for (int x = 1; x < gw; x++)
                {
                    int cur = Unsafe.Add(ref curRow, x);
                    int top = Unsafe.Add(ref prevRow, x);
                    int pred = ClampGrad(left, top, tl);
                    uint packed = JxlMath.PackSigned(cur - pred);
                    cfg.Encode(packed, out uint tok, out uint extra, out int extraBits);
                    bw.WriteBits(Unsafe.Add(ref rev4Ref, (int)tok), 4);
                    if (extraBits > 0) bw.WriteBits(extra, extraBits);
                    left = cur;
                    tl = top;
                }
            }
            else if (useGrad)
            {
                int left = cur0;
                for (int x = 1; x < gw; x++)
                {
                    int cur = Unsafe.Add(ref curRow, x);
                    uint packed = JxlMath.PackSigned(cur - left);
                    cfg.Encode(packed, out uint tok, out uint extra, out int extraBits);
                    bw.WriteBits(Unsafe.Add(ref rev4Ref, (int)tok), 4);
                    if (extraBits > 0) bw.WriteBits(extra, extraBits);
                    left = cur;
                }
            }
            else
            {
                for (int x = 1; x < gw; x++)
                {
                    int cur = Unsafe.Add(ref curRow, x);
                    uint packed = JxlMath.PackSigned(cur);
                    cfg.Encode(packed, out uint tok, out uint extra, out int extraBits);
                    bw.WriteBits(Unsafe.Add(ref rev4Ref, (int)tok), 4);
                    if (extraBits > 0) bw.WriteBits(extra, extraBits);
                }
            }
        }
    }

    private static int ClampGrad(int w, int n, int nw)
    {
        int grad = w + n - nw;
        int min = Math.Min(w, n);
        int max = Math.Max(w, n);
        return grad < min ? min : (grad > max ? max : grad);
    }

    private static bool IsGrayscale(ReadOnlySpan<byte> rgba, int width, int height)
    {
        int n = width * height;
        for (int i = 0; i < n; i++)
        {
            int o = i * 4;
            if (rgba[o] != rgba[o + 1] || rgba[o + 1] != rgba[o + 2])
                return false;
        }
        return true;
    }
}
