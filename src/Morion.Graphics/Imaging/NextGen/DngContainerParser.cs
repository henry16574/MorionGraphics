using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Imaging.NextGen;

internal sealed class DngIfdMetadata
{
    public int Width { get; set; }
    public int Height { get; set; }
    public int BitsPerSample { get; set; } = 16;
    public int SamplesPerPixel { get; set; } = 1;
    public int Compression { get; set; } = 1;
    public int PhotometricInterpretation { get; set; } = 32803;
    public int Orientation { get; set; } = 1;
    public bool HasOrientation { get; set; }
    public int PlanarConfiguration { get; set; } = 1;
    public int Predictor { get; set; } = 1;
    public int SampleFormat { get; set; } = 1;
    public int NewSubfileType { get; set; }
    public int RowsPerStrip { get; set; }
    public uint[] StripOffsets { get; set; } = [];
    public uint[] StripByteCounts { get; set; } = [];
    public int TileWidth { get; set; }
    public int TileLength { get; set; }
    public uint[] TileOffsets { get; set; } = [];
    public uint[] TileByteCounts { get; set; } = [];
    public byte[] CfaPattern { get; set; } = [0, 1, 1, 2]; // RGGB
    public int CfaPatternDimCols { get; set; } = 2;
    public int CfaPatternDimRows { get; set; } = 2;
    public float[] BlackLevel { get; set; } = [];
    public float[] WhiteLevel { get; set; } = [];
    public ushort[] LinearizationTable { get; set; } = [];
    public float[] AsShotNeutral { get; set; } = [];
    public float[] ColorMatrix1 { get; set; } = [];
    public float BaselineExposure { get; set; }
    public bool HasBaselineExposure { get; set; }
    public int[] ActiveArea { get; set; } = []; // top, left, bottom, right
    public float[] DefaultCropOrigin { get; set; } = [];
    public float[] DefaultCropSize { get; set; } = [];
    public bool HasDngVersion { get; set; }
}

/// <summary>
/// 零像素解碼之 Adobe DNG / TIFF-EP 容器與 IFD 標頭解析器（內建於核心 <c>Morion.Graphics</c>）：
/// 支援 <c>II</c>/<c>MM</c> 端序偵測、<c>DNGVersion</c> 嗅探、<c>SubIFDs</c> 走訪與主動區域裁切尺寸計算。
/// </summary>
internal static class DngContainerParser
{
    public static bool IsDng(ReadOnlySpan<byte> data)
    {
        if (!TryGetEndianness(data, out bool be, out int ifd0) || ifd0 <= 0) return false;
        return ContainsDngVersionTag(data, be, ifd0, depth: 0, new HashSet<int>());
    }

    public static bool TryParseDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (!TryParseHeaderInfo(data, out width, out height, out _, out _))
            return false;
        return width > 0 && height > 0;
    }

    public static bool TryParseHeaderInfo(
        ReadOnlySpan<byte> data, out int width, out int height, out int bitsPerSample, out EncodedOrigin origin)
    {
        width = height = bitsPerSample = 0;
        origin = EncodedOrigin.TopLeft;
        if (!TrySelectPrimaryIfd(data, out _, out DngIfdMetadata? meta) || meta.Width <= 0 || meta.Height <= 0)
            return false;

        ResolveCropRect(meta.Width, meta.Height, meta, out _, out _, out width, out height);
        bitsPerSample = Math.Clamp(meta.BitsPerSample, 8, 16);
        origin = meta.Orientation is >= 1 and <= 8 ? (EncodedOrigin)meta.Orientation : EncodedOrigin.TopLeft;
        if (meta.Orientation is >= 5 and <= 8) (width, height) = (height, width);
        return width > 0 && height > 0;
    }

    internal static bool TrySelectPrimaryIfd(ReadOnlySpan<byte> data, out bool be, [NotNullWhen(true)] out DngIfdMetadata? best)
    {
        best = null;
        if (!TryGetEndianness(data, out be, out int ifd0)) return false;

        var candidates = new List<DngIfdMetadata>();
        CollectIfds(data, be, ifd0, depth: 0, candidates, new HashSet<int>());

        bool sawDngVer = false;
        foreach (DngIfdMetadata m in candidates)
        {
            if (m.HasDngVersion) sawDngVer = true;
            if (m.Width <= 0 || m.Height <= 0) continue;
            if (best is null)
            {
                best = m;
                continue;
            }
            bool mMain = m.NewSubfileType == 0;
            bool bMain = best.NewSubfileType == 0;
            if ((mMain && !bMain) || (mMain == bMain && (long)m.Width * m.Height > (long)best.Width * best.Height))
            {
                best = m;
            }
        }
        if (sawDngVer && best is not null && candidates.Count > 0 && !ReferenceEquals(best, candidates[0]))
        {
            DngIfdMetadata root = candidates[0];
            if (!best.HasOrientation && root.HasOrientation)
            {
                best.Orientation = root.Orientation;
                best.HasOrientation = true;
            }
            if (best.ColorMatrix1.Length == 0 && root.ColorMatrix1.Length > 0) best.ColorMatrix1 = root.ColorMatrix1;
            if (best.AsShotNeutral.Length == 0 && root.AsShotNeutral.Length > 0) best.AsShotNeutral = root.AsShotNeutral;
            if (!best.HasBaselineExposure && root.HasBaselineExposure)
            {
                best.BaselineExposure = root.BaselineExposure;
                best.HasBaselineExposure = true;
            }
            if (best.BlackLevel.Length == 0 && root.BlackLevel.Length > 0) best.BlackLevel = root.BlackLevel;
            if (best.WhiteLevel.Length == 0 && root.WhiteLevel.Length > 0) best.WhiteLevel = root.WhiteLevel;
            if (best.ActiveArea.Length == 0 && root.ActiveArea.Length > 0) best.ActiveArea = root.ActiveArea;
            if (best.DefaultCropOrigin.Length == 0 && root.DefaultCropOrigin.Length > 0) best.DefaultCropOrigin = root.DefaultCropOrigin;
            if (best.DefaultCropSize.Length == 0 && root.DefaultCropSize.Length > 0) best.DefaultCropSize = root.DefaultCropSize;
        }
        return sawDngVer && best is not null;
    }

    internal static void ResolveCropRect(int rawW, int rawH, DngIfdMetadata meta, out int cx, out int cy, out int cw, out int ch)
    {
        int ax0 = 0, ay0 = 0, ax1 = rawW, ay1 = rawH;
        if (meta.ActiveArea.Length >= 4)
        {
            ay0 = Math.Clamp(meta.ActiveArea[0], 0, rawH - 1);
            ax0 = Math.Clamp(meta.ActiveArea[1], 0, rawW - 1);
            ay1 = Math.Clamp(meta.ActiveArea[2], ay0 + 1, rawH);
            ax1 = Math.Clamp(meta.ActiveArea[3], ax0 + 1, rawW);
        }

        int dx = meta.DefaultCropOrigin.Length >= 2 ? (int)MathF.Round(meta.DefaultCropOrigin[0]) : 0;
        int dy = meta.DefaultCropOrigin.Length >= 2 ? (int)MathF.Round(meta.DefaultCropOrigin[1]) : 0;
        int dw = meta.DefaultCropSize.Length >= 2 ? (int)MathF.Round(meta.DefaultCropSize[0]) : (ax1 - ax0);
        int dh = meta.DefaultCropSize.Length >= 2 ? (int)MathF.Round(meta.DefaultCropSize[1]) : (ay1 - ay0);

        cx = Math.Clamp(ax0 + dx, ax0, ax1 - 1);
        cy = Math.Clamp(ay0 + dy, ay0, ay1 - 1);
        cw = Math.Clamp(dw, 1, ax1 - cx);
        ch = Math.Clamp(dh, 1, ay1 - cy);
    }

    private static bool TryGetEndianness(ReadOnlySpan<byte> data, out bool bigEndian, out int ifd0Offset)
    {
        bigEndian = false;
        ifd0Offset = 0;
        if (data.Length < 8) return false;
        if (data[0] == 'I' && data[1] == 'I') bigEndian = false;
        else if (data[0] == 'M' && data[1] == 'M') bigEndian = true;
        else return false;

        ushort magic = ReadU16(data.Slice(2, 2), bigEndian);
        if (magic != 42) return false;
        ifd0Offset = (int)ReadU32(data.Slice(4, 4), bigEndian);
        return ifd0Offset > 0 && ifd0Offset < data.Length;
    }

    private static bool ContainsDngVersionTag(ReadOnlySpan<byte> data, bool be, int ifdOffset, int depth, HashSet<int> visited)
    {
        if (depth > 3 || ifdOffset <= 0 || ifdOffset + 2 > data.Length || visited.Count >= 64 || !visited.Add(ifdOffset)) return false;
        int cnt = ReadU16(data.Slice(ifdOffset, 2), be);
        int pos = ifdOffset + 2;
        for (int i = 0; i < cnt && pos + 12 <= data.Length; i++, pos += 12)
        {
            ushort tag = ReadU16(data.Slice(pos, 2), be);
            if (tag == 0xC612) return true;
            if (tag == 0x014A) // SubIFDs
            {
                ushort type = ReadU16(data.Slice(pos + 2, 2), be);
                uint count = ReadU32(data.Slice(pos + 4, 4), be);
                foreach (uint sub in ReadU32Values(data, pos, type, count, be))
                    if (ContainsDngVersionTag(data, be, (int)sub, depth + 1, visited)) return true;
            }
        }
        return false;
    }

    private static void CollectIfds(ReadOnlySpan<byte> data, bool be, int ifdOffset, int depth, List<DngIfdMetadata> output, HashSet<int> visited)
    {
        while (depth <= 3 && ifdOffset > 0 && ifdOffset + 2 <= data.Length && visited.Count < 64 && visited.Add(ifdOffset))
        {
            var meta = new DngIfdMetadata();
            int cnt = ReadU16(data.Slice(ifdOffset, 2), be);
            int pos = ifdOffset + 2;
            var subIfds = new List<uint>();

            for (int i = 0; i < cnt && pos + 12 <= data.Length; i++, pos += 12)
            {
                ushort tag = ReadU16(data.Slice(pos, 2), be);
                ushort type = ReadU16(data.Slice(pos + 2, 2), be);
                uint count = ReadU32(data.Slice(pos + 4, 4), be);

                switch (tag)
                {
                    case 0x00FE: meta.NewSubfileType = (int)ReadFirstU32(data, pos, type, count, be); break;
                    case 0x0100: meta.Width = (int)ReadFirstU32(data, pos, type, count, be); break;
                    case 0x0101: meta.Height = (int)ReadFirstU32(data, pos, type, count, be); break;
                    case 0x0102: meta.BitsPerSample = (int)ReadFirstU32(data, pos, type, count, be); break;
                    case 0x0103: meta.Compression = (int)ReadFirstU32(data, pos, type, count, be); break;
                    case 0x0106: meta.PhotometricInterpretation = (int)ReadFirstU32(data, pos, type, count, be); break;
                    case 0x0111: meta.StripOffsets = ReadU32Values(data, pos, type, count, be); break;
                    case 0x0112: meta.Orientation = (int)ReadFirstU32(data, pos, type, count, be); meta.HasOrientation = true; break;
                    case 0x0115: meta.SamplesPerPixel = (int)ReadFirstU32(data, pos, type, count, be); break;
                    case 0x0116: meta.RowsPerStrip = (int)ReadFirstU32(data, pos, type, count, be); break;
                    case 0x0117: meta.StripByteCounts = ReadU32Values(data, pos, type, count, be); break;
                    case 0x011C: meta.PlanarConfiguration = (int)ReadFirstU32(data, pos, type, count, be); break;
                    case 0x013D: meta.Predictor = (int)ReadFirstU32(data, pos, type, count, be); break;
                    case 0x0142: meta.TileWidth = (int)ReadFirstU32(data, pos, type, count, be); break;
                    case 0x0143: meta.TileLength = (int)ReadFirstU32(data, pos, type, count, be); break;
                    case 0x0144: meta.TileOffsets = ReadU32Values(data, pos, type, count, be); break;
                    case 0x0145: meta.TileByteCounts = ReadU32Values(data, pos, type, count, be); break;
                    case 0x014A: subIfds.AddRange(ReadU32Values(data, pos, type, count, be)); break;
                    case 0x0153: meta.SampleFormat = (int)ReadFirstU32(data, pos, type, count, be); break;
                    case 0x828E: meta.CfaPattern = ReadBytes(data, pos, count, be); break;
                    case 0xC612: meta.HasDngVersion = true; break;
                    case 0xC618: meta.LinearizationTable = ReadU16Values(data, pos, type, count, be); break;
                    case 0xC61A: meta.BlackLevel = ReadFloatValues(data, pos, type, count, be); break;
                    case 0xC61D: meta.WhiteLevel = ReadFloatValues(data, pos, type, count, be); break;
                    case 0xC61F: meta.DefaultCropOrigin = ReadFloatValues(data, pos, type, count, be); break;
                    case 0xC620: meta.DefaultCropSize = ReadFloatValues(data, pos, type, count, be); break;
                    case 0xC621: meta.ColorMatrix1 = ReadFloatValues(data, pos, type, count, be); break;
                    case 0xC628: meta.AsShotNeutral = ReadFloatValues(data, pos, type, count, be); break;
                    case 0xC62A:
                    {
                        float[] ev = ReadFloatValues(data, pos, type, count, be);
                        if (ev.Length > 0)
                        {
                            meta.BaselineExposure = ev[0];
                            meta.HasBaselineExposure = true;
                        }
                        break;
                    }
                    case 0xC68D:
                    {
                        uint[] aa = ReadU32Values(data, pos, type, count, be);
                        meta.ActiveArea = Array.ConvertAll(aa, static x => (int)x);
                        break;
                    }
                }
            }
            output.Add(meta);
            foreach (uint sub in subIfds) CollectIfds(data, be, (int)sub, depth + 1, output, visited);
            if (pos + 4 > data.Length) break;
            ifdOffset = (int)ReadU32(data.Slice(pos, 4), be);
        }
    }

    private static uint ReadFirstU32(ReadOnlySpan<byte> data, int entryPos, ushort type, uint count, bool be)
    {
        uint[] arr = ReadU32Values(data, entryPos, type, count, be);
        return arr.Length > 0 ? arr[0] : 0u;
    }

    private static byte[] ReadBytes(ReadOnlySpan<byte> data, int entryPos, uint count, bool be)
    {
        int n = (int)Math.Min(count, 64u);
        if (n <= 0) return [];
        int off = n <= 4 ? entryPos + 8 : (int)ReadU32(data.Slice(entryPos + 8, 4), be);
        if (off < 0 || n > data.Length - off) return [];
        return data.Slice(off, n).ToArray();
    }

    private static ushort[] ReadU16Values(ReadOnlySpan<byte> data, int entryPos, ushort type, uint count, bool be)
    {
        uint[] u = ReadU32Values(data, entryPos, type, count, be);
        return Array.ConvertAll(u, static x => (ushort)Math.Clamp(x, 0u, 65535u));
    }

    private static uint[] ReadU32Values(ReadOnlySpan<byte> data, int entryPos, ushort type, uint count, bool be)
    {
        int elemSz = type switch { 1 or 2 or 6 or 7 => 1, 3 or 8 => 2, _ => 4 };
        int n = (int)Math.Min(count, 65536u);
        if (n == 0) return [];
        int totalBytes = n * elemSz;
        int off = totalBytes <= 4 ? entryPos + 8 : (int)ReadU32(data.Slice(entryPos + 8, 4), be);
        if (off < 0 || (long)off + totalBytes > data.Length) return [];

        uint[] res = new uint[n];
        for (int i = 0; i < n; i++)
        {
            int p = off + (i * elemSz);
            res[i] = elemSz == 1 ? data[p] : elemSz == 2 ? ReadU16(data.Slice(p, 2), be) : ReadU32(data.Slice(p, 4), be);
        }
        return res;
    }

    private static float[] ReadFloatValues(ReadOnlySpan<byte> data, int entryPos, ushort type, uint count, bool be)
    {
        int elemSz = type is 5 or 10 or 12 ? 8 : type is 3 or 8 ? 2 : 4;
        int n = (int)Math.Min(count, 64u);
        if (n == 0) return [];
        int totalBytes = n * elemSz;
        int off = totalBytes <= 4 ? entryPos + 8 : (int)ReadU32(data.Slice(entryPos + 8, 4), be);
        if (off < 0 || (long)off + totalBytes > data.Length) return [];

        float[] res = new float[n];
        for (int i = 0; i < n; i++)
        {
            int p = off + (i * elemSz);
            res[i] = type switch
            {
                5 => ReadU32(data.Slice(p, 4), be) / MathF.Max(1f, ReadU32(data.Slice(p + 4, 4), be)),
                10 => ReadI32(data.Slice(p, 4), be) / MathF.Max(1f, MathF.Abs(ReadI32(data.Slice(p + 4, 4), be))),
                11 => BitConverter.Int32BitsToSingle(ReadI32(data.Slice(p, 4), be)),
                12 => (float)BitConverter.Int64BitsToDouble(be ? BinaryPrimitives.ReadInt64BigEndian(data.Slice(p, 8)) : BinaryPrimitives.ReadInt64LittleEndian(data.Slice(p, 8))),
                3 => ReadU16(data.Slice(p, 2), be),
                _ => ReadU32(data.Slice(p, 4), be)
            };
        }
        return res;
    }

    private static ushort ReadU16(ReadOnlySpan<byte> s, bool be) => be ? BinaryPrimitives.ReadUInt16BigEndian(s) : BinaryPrimitives.ReadUInt16LittleEndian(s);
    private static uint ReadU32(ReadOnlySpan<byte> s, bool be) => be ? BinaryPrimitives.ReadUInt32BigEndian(s) : BinaryPrimitives.ReadUInt32LittleEndian(s);
    private static int ReadI32(ReadOnlySpan<byte> s, bool be) => be ? BinaryPrimitives.ReadInt32BigEndian(s) : BinaryPrimitives.ReadInt32LittleEndian(s);
}
