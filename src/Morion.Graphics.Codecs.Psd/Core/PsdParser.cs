using Morion.Graphics.Imaging;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Codecs.Psd;

internal static class PsdParser
{
    public static bool IsPsd(ReadOnlySpan<byte> data)
    {
        if (data.Length < 26) return false;
        if (!data[..4].SequenceEqual("8BPS"u8)) return false;
        ushort version = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        if (version is not (1 or 2)) return false;
        ushort channels = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(12, 2));
        if (channels is < 1 or > 56) return false;
        uint height = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(14, 4));
        uint width = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(18, 4));
        uint maxDim = version == 2 ? 300_000u : 30_000u;
        if (height == 0 || width == 0 || height > maxDim || width > maxDim) return false;
        ushort depth = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(22, 2));
        return depth is 1 or 8 or 16 or 32;
    }

    public static PsdBlendMode ParseBlendMode(ReadOnlySpan<byte> key4, out string keyString)
    {
        keyString = Encoding.ASCII.GetString(key4);
        return keyString switch
        {
            "pass" => PsdBlendMode.PassThrough,
            "dark" => PsdBlendMode.Darken,
            "mul " => PsdBlendMode.Multiply,
            "idiv" => PsdBlendMode.ColorBurn,
            "lbrn" => PsdBlendMode.LinearBurn,
            "lite" => PsdBlendMode.Lighten,
            "scrn" => PsdBlendMode.Screen,
            "div " => PsdBlendMode.ColorDodge,
            "lddg" => PsdBlendMode.LinearDodge,
            "over" => PsdBlendMode.Overlay,
            "sLit" => PsdBlendMode.SoftLight,
            "hLit" => PsdBlendMode.HardLight,
            "diff" => PsdBlendMode.Difference,
            "smud" => PsdBlendMode.Exclusion,
            _ => PsdBlendMode.Normal
        };
    }

    public static ReadOnlySpan<byte> GetBlendModeKeyBytes(PsdBlendMode mode) => mode switch
    {
        PsdBlendMode.PassThrough => "pass"u8,
        PsdBlendMode.Darken => "dark"u8,
        PsdBlendMode.Multiply => "mul "u8,
        PsdBlendMode.ColorBurn => "idiv"u8,
        PsdBlendMode.LinearBurn => "lbrn"u8,
        PsdBlendMode.Lighten => "lite"u8,
        PsdBlendMode.Screen => "scrn"u8,
        PsdBlendMode.ColorDodge => "div "u8,
        PsdBlendMode.LinearDodge => "lddg"u8,
        PsdBlendMode.Overlay => "over"u8,
        PsdBlendMode.SoftLight => "sLit"u8,
        PsdBlendMode.HardLight => "hLit"u8,
        PsdBlendMode.Difference => "diff"u8,
        PsdBlendMode.Exclusion => "smud"u8,
        _ => "norm"u8
    };

    public static bool TryParseContainer(
        ReadOnlySpan<byte> data,
        bool parseLayers,
        [NotNullWhen(true)] out PsdParsedContainer? container,
        [NotNullWhen(false)] out string? error)
    {
        container = null;
        if (!IsPsd(data))
        {
            error = "PSD_INVALID_HEADER: Invalid 8BPS signature or unsupported header parameters.";
            return false;
        }

        bool isPsb = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2)) == 2;
        int channels = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(12, 2));
        int height = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(14, 4));
        int width = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(18, 4));
        int depth = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(22, 2));
        var colorMode = (PsdColorMode)BinaryPrimitives.ReadUInt16BigEndian(data.Slice(24, 2));

        int pos = 26;
        if (pos + 4 > data.Length) { error = "PSD_COLOR_MODE_TRUNCATED"; return false; }
        uint colorModeLen = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
        pos += 4;
        if (colorModeLen > (uint)(data.Length - pos)) { error = "PSD_COLOR_MODE_OUT_OF_RANGE"; return false; }
        if (colorMode == PsdColorMode.Indexed && colorModeLen < 768)
        {
            error = "PSD_INDEXED_PALETTE_MISSING: Indexed color mode requires 768-byte palette.";
            return false;
        }
        int colorModeOffset = pos;
        pos += (int)colorModeLen;

        if (pos + 4 > data.Length) { error = "PSD_IMAGE_RESOURCES_TRUNCATED"; return false; }
        uint imgResLen = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
        pos += 4;
        if (imgResLen > (uint)(data.Length - pos)) { error = "PSD_IMAGE_RESOURCES_OUT_OF_RANGE"; return false; }
        ParseImageResources(data.Slice(pos, (int)imgResLen), out ColorSpace cs, out float hDpi, out float vDpi, out int transIdx);
        pos += (int)imgResLen;

        int lmLenFieldBytes = isPsb ? 8 : 4;
        if (pos + lmLenFieldBytes > data.Length) { error = "PSD_LAYER_MASK_SECTION_TRUNCATED"; return false; }
        long lmSectionLen = isPsb
            ? (long)BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos, 8))
            : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
        pos += lmLenFieldBytes;
        if (lmSectionLen < 0 || lmSectionLen > data.Length - pos)
        {
            error = "PSD_LAYER_MASK_SECTION_OUT_OF_RANGE";
            return false;
        }

        int layerMaskStart = pos;
        int mergedOffset = pos + (int)lmSectionLen;
        int mergedLength = data.Length - mergedOffset;

        bool negLayerAlpha = false;
        PsdParsedLayer[] layers = [];
        if (lmSectionLen >= (isPsb ? 10 : 6))
        {
            ReadOnlySpan<byte> lmSpan = data.Slice(layerMaskStart, (int)lmSectionLen);
            long layerInfoLen = isPsb
                ? (long)BinaryPrimitives.ReadUInt64BigEndian(lmSpan[..8])
                : BinaryPrimitives.ReadUInt32BigEndian(lmSpan[..4]);
            int liStart = isPsb ? 8 : 4;

            if (layerInfoLen >= 2 && layerInfoLen <= lmSpan.Length - liStart)
            {
                short rawCount = BinaryPrimitives.ReadInt16BigEndian(lmSpan.Slice(liStart, 2));
                if (rawCount < 0) negLayerAlpha = true;
                if (parseLayers)
                {
                    if (!TryParseLayerInfoBlock(data, layerMaskStart + liStart, (int)layerInfoLen, isPsb, out layers, out negLayerAlpha, out error))
                        return false;
                }
            }
            else if (layerInfoLen == 0)
            {
                // 16-bit / 32-bit Photoshop PSD 常將圖層區塊存於全域附加區塊 Lr16 / Lr32
                int globalPos = liStart;
                if (globalPos + 4 <= lmSpan.Length)
                {
                    uint globalMaskLen = BinaryPrimitives.ReadUInt32BigEndian(lmSpan.Slice(globalPos, 4));
                    if (globalMaskLen <= (uint)(lmSpan.Length - globalPos - 4))
                    {
                        globalPos += 4 + (int)globalMaskLen;
                        if (!TryFindAndParseLr16OrLr32(data, layerMaskStart + globalPos, (int)lmSectionLen - globalPos, isPsb, parseLayers, ref layers, ref negLayerAlpha, out error))
                            return false;
                    }
                }
            }
        }

        container = new PsdParsedContainer
        {
            IsPsb = isPsb,
            Width = width,
            Height = height,
            Channels = channels,
            BitsPerChannel = depth,
            ColorMode = colorMode,
            ColorSpace = cs,
            HorizontalDpi = hDpi,
            VerticalDpi = vDpi,
            TransparencyPaletteIndex = transIdx,
            HasNegativeLayerCountAlpha = negLayerAlpha,
            ColorModeDataOffset = colorModeOffset,
            ColorModeDataLength = (int)colorModeLen,
            MergedImageOffset = mergedOffset,
            MergedImageLength = mergedLength,
            Layers = layers
        };
        error = null;
        return true;
    }

    private static bool TryFindAndParseLr16OrLr32(
        ReadOnlySpan<byte> fullData, int absOffset, int length, bool isPsb, bool parseLayers,
        ref PsdParsedLayer[] layers, ref bool negLayerAlpha, [NotNullWhen(false)] out string? error)
    {
        error = null;
        int p = absOffset, end = absOffset + length;
        while (p + 12 <= end)
        {
            ReadOnlySpan<byte> sig = fullData.Slice(p, 4);
            if (!sig.SequenceEqual("8BIM"u8) && !sig.SequenceEqual("8B64"u8)) break;
            ReadOnlySpan<byte> key = fullData.Slice(p + 4, 4);
            bool use64 = isPsb && (sig.SequenceEqual("8B64"u8) ||
                key.SequenceEqual("Lr16"u8) || key.SequenceEqual("Lr32"u8) || key.SequenceEqual("LMsk"u8) ||
                key.SequenceEqual("Layr"u8) || key.SequenceEqual("Mt16"u8) || key.SequenceEqual("Mt32"u8) ||
                key.SequenceEqual("Mtrn"u8) || key.SequenceEqual("Alph"u8) || key.SequenceEqual("FMsk"u8) ||
                key.SequenceEqual("lnk2"u8) || key.SequenceEqual("FEid"u8) || key.SequenceEqual("FXid"u8) ||
                key.SequenceEqual("PxSD"u8));
            long bLen;
            int hdrSize;
            if (use64)
            {
                if (p + 16 > end) break;
                bLen = (long)BinaryPrimitives.ReadUInt64BigEndian(fullData.Slice(p + 8, 8));
                hdrSize = 16;
            }
            else
            {
                bLen = BinaryPrimitives.ReadUInt32BigEndian(fullData.Slice(p + 8, 4));
                hdrSize = 12;
            }
            int remaining = end - (p + hdrSize);
            if (bLen < 0 || bLen > remaining) break;

            if ((key.SequenceEqual("Lr16"u8) || key.SequenceEqual("Lr32"u8)) && bLen >= 2)
            {
                short rc = BinaryPrimitives.ReadInt16BigEndian(fullData.Slice(p + hdrSize, 2));
                if (rc < 0) negLayerAlpha = true;
                if (parseLayers)
                {
                    if (!TryParseLayerInfoBlock(fullData, p + hdrSize, (int)bLen, isPsb, out PsdParsedLayer[]? parsed, out bool nl, out error))
                        return false;
                    layers = parsed;
                    if (nl) negLayerAlpha = true;
                }
                return true;
            }
            long remAfter = remaining - bLen;
            long padAdd = (4 - (bLen & 3)) & 3;
            p += hdrSize + (int)bLen + (int)Math.Min(padAdd, remAfter);
        }
        return true;
    }

    private static bool TryParseLayerInfoBlock(
        ReadOnlySpan<byte> fullData, int absStart, int blockLen, bool isPsb,
        out PsdParsedLayer[] layers, out bool negLayerAlpha, [NotNullWhen(false)] out string? error)
    {
        layers = [];
        negLayerAlpha = false;
        error = null;
        int end = absStart + blockLen;
        if (absStart + 2 > end) return true;

        short rawLayerCount = BinaryPrimitives.ReadInt16BigEndian(fullData.Slice(absStart, 2));
        if (rawLayerCount < 0) negLayerAlpha = true;
        int layerCount = Math.Abs((int)rawLayerCount);
        if (layerCount == 0) return true;
        if (layerCount > 8192) { error = "PSD_TOO_MANY_LAYERS"; return false; }

        int pos = absStart + 2;
        var tempRecords = new (PsdLayerInfo Info, RectI MaskRect, byte MaskDef, bool MaskDis, bool MaskRel, bool MaskInv, (short Id, long Len)[] ChDefs)[layerCount];

        for (int i = 0; i < layerCount; i++)
        {
            if (pos + 18 > end) { error = "PSD_LAYER_RECORD_TRUNCATED"; return false; }
            int top = BinaryPrimitives.ReadInt32BigEndian(fullData.Slice(pos, 4));
            int left = BinaryPrimitives.ReadInt32BigEndian(fullData.Slice(pos + 4, 4));
            int bottom = BinaryPrimitives.ReadInt32BigEndian(fullData.Slice(pos + 8, 4));
            int right = BinaryPrimitives.ReadInt32BigEndian(fullData.Slice(pos + 12, 4));
            ushort chCount = BinaryPrimitives.ReadUInt16BigEndian(fullData.Slice(pos + 16, 2));
            pos += 18;

            if (chCount is < 1 or > 64) { error = "PSD_LAYER_INVALID_CHANNEL_COUNT"; return false; }
            int chEntryBytes = isPsb ? 10 : 6;
            if (pos + (chCount * chEntryBytes) + 16 > end) { error = "PSD_LAYER_CHANNELS_TRUNCATED"; return false; }

            var chDefs = new (short Id, long Len)[chCount];
            bool hasTrans = false, hasMaskChan = false;
            for (int c = 0; c < chCount; c++)
            {
                short cid = BinaryPrimitives.ReadInt16BigEndian(fullData.Slice(pos, 2));
                long clen = isPsb
                    ? (long)BinaryPrimitives.ReadUInt64BigEndian(fullData.Slice(pos + 2, 8))
                    : BinaryPrimitives.ReadUInt32BigEndian(fullData.Slice(pos + 2, 4));
                if (clen < 0) { error = "PSD_LAYER_NEGATIVE_CHANNEL_LEN"; return false; }
                chDefs[c] = (cid, clen);
                if (cid == -1) hasTrans = true;
                if (cid == -2) hasMaskChan = true;
                pos += chEntryBytes;
            }

            if (!fullData.Slice(pos, 4).SequenceEqual("8BIM"u8)) { error = "PSD_LAYER_BLEND_SIG_INVALID"; return false; }
            PsdBlendMode blend = ParseBlendMode(fullData.Slice(pos + 4, 4), out string blendKey);
            byte opacity = fullData[pos + 8];
            byte clipping = fullData[pos + 9];
            byte flags = fullData[pos + 10];
            uint extraLen = BinaryPrimitives.ReadUInt32BigEndian(fullData.Slice(pos + 12, 4));
            pos += 16;

            if (extraLen > (uint)(end - pos)) { error = "PSD_LAYER_EXTRA_TRUNCATED"; return false; }
            ReadOnlySpan<byte> extra = fullData.Slice(pos, (int)extraLen);
            pos += (int)extraLen;

            ParseLayerExtraData(extra, isPsb, out string layerName, out RectI maskRect, out byte maskDef, out bool maskDis, out bool maskRel, out bool maskInv, out bool isGrpStart, out bool isGrpEnd, ref blend, ref blendKey);
            long bwLong = (long)right - left;
            long bhLong = (long)bottom - top;
            if (bwLong > RgbaImage.MaxPixelCount || bhLong > RgbaImage.MaxPixelCount || (bwLong > 0 && bhLong > 0 && bwLong * bhLong > RgbaImage.MaxPixelCount))
            {
                error = "PSD_LAYER_DIMENSIONS_TOO_LARGE";
                return false;
            }
            int lW = bwLong > 0 ? (int)bwLong : 0;
            int lH = bhLong > 0 ? (int)bhLong : 0;
            var bounds = new RectI(left, top, lW, lH);
            bool visible = (flags & 0x02) == 0;
            bool hasEffectiveMask = hasMaskChan && !maskDis && (!maskRect.IsEmpty || maskDef < 255);
            var info = new PsdLayerInfo(
                i, layerName, bounds, opacity, blend, blendKey, visible, clipping != 0,
                isGrpStart, isGrpEnd, chCount, hasTrans, hasEffectiveMask);
            tempRecords[i] = (info, maskRect, maskDef, maskDis, maskRel, maskInv, chDefs);
        }

        var result = new PsdParsedLayer[layerCount];
        for (int i = 0; i < layerCount; i++)
        {
            var rec = tempRecords[i];
            var chArr = new PsdChannelRecord[rec.ChDefs.Length];
            for (int c = 0; c < rec.ChDefs.Length; c++)
            {
                long len = rec.ChDefs[c].Len;
                if (len < 0 || len > end - pos) { error = "PSD_LAYER_PIXEL_DATA_TRUNCATED"; return false; }
                chArr[c] = new PsdChannelRecord(rec.ChDefs[c].Id, pos, len);
                pos += (int)len;
            }
            result[i] = new PsdParsedLayer
            {
                Info = rec.Info,
                MaskBounds = rec.MaskRect,
                MaskDefaultColor = rec.MaskDef,
                MaskDisabled = rec.MaskDis,
                MaskRelativeToLayer = rec.MaskRel,
                MaskInverted = rec.MaskInv,
                Channels = chArr
            };
        }

        layers = result;
        return true;
    }

    private static void ParseLayerExtraData(
        ReadOnlySpan<byte> extra, bool isPsb,
        out string name, out RectI maskBounds, out byte maskDefault, out bool maskDisabled,
        out bool maskRelative, out bool maskInverted,
        out bool isGroupStart, out bool isGroupEnd, ref PsdBlendMode blend, ref string blendKey)
    {
        name = string.Empty;
        maskBounds = RectI.Empty;
        maskDefault = 255;
        maskDisabled = false;
        maskRelative = false;
        maskInverted = false;
        isGroupStart = false;
        isGroupEnd = false;
        if (extra.Length < 8) return;

        int p = 0;
        uint maskDataLen = BinaryPrimitives.ReadUInt32BigEndian(extra[..4]);
        p += 4;
        if (maskDataLen >= 20 && maskDataLen <= (uint)(extra.Length - p))
        {
            int mTop = BinaryPrimitives.ReadInt32BigEndian(extra.Slice(p, 4));
            int mLeft = BinaryPrimitives.ReadInt32BigEndian(extra.Slice(p + 4, 4));
            int mBottom = BinaryPrimitives.ReadInt32BigEndian(extra.Slice(p + 8, 4));
            int mRight = BinaryPrimitives.ReadInt32BigEndian(extra.Slice(p + 12, 4));
            maskDefault = extra[p + 16];
            byte mFlags = extra[p + 17];
            maskRelative = (mFlags & 0x01) != 0;
            maskDisabled = (mFlags & 0x02) != 0;
            maskInverted = (mFlags & 0x04) != 0;
            long mwLong = (long)mRight - mLeft;
            long mhLong = (long)mBottom - mTop;
            if (mwLong > 0 && mhLong > 0 && mwLong <= RgbaImage.MaxPixelCount && mhLong <= RgbaImage.MaxPixelCount && mwLong * mhLong <= RgbaImage.MaxPixelCount)
                maskBounds = new RectI(mLeft, mTop, (int)mwLong, (int)mhLong);
        }
        p += (int)Math.Min(maskDataLen, (uint)(extra.Length - p));

        if (p + 4 > extra.Length) return;
        uint blendRangeLen = BinaryPrimitives.ReadUInt32BigEndian(extra.Slice(p, 4));
        p += 4 + (int)Math.Min(blendRangeLen, (uint)(extra.Length - p - 4));

        if (p >= extra.Length) return;
        int pascalLen = extra[p];
        int availPascal = Math.Min(pascalLen, extra.Length - p - 1);
        if (availPascal > 0)
            name = Encoding.UTF8.GetString(extra.Slice(p + 1, availPascal));
        int paddedPascal = ((1 + pascalLen) + 3) & ~3;
        p += Math.Min(paddedPascal, extra.Length - p);

        while (p + 12 <= extra.Length)
        {
            ReadOnlySpan<byte> sig = extra.Slice(p, 4);
            if (!sig.SequenceEqual("8BIM"u8) && !sig.SequenceEqual("8B64"u8)) break;
            ReadOnlySpan<byte> key = extra.Slice(p + 4, 4);
            bool is64 = isPsb && (key.SequenceEqual("LMsk"u8) || key.SequenceEqual("Lr16"u8) || key.SequenceEqual("Lr32"u8) || key.SequenceEqual("Layr"u8) || key.SequenceEqual("Mt16"u8) || key.SequenceEqual("Mt32"u8) || key.SequenceEqual("Mtrn"u8) || key.SequenceEqual("Alph"u8) || key.SequenceEqual("FMsk"u8) || key.SequenceEqual("lnk2"u8) || key.SequenceEqual("FEid"u8) || key.SequenceEqual("FXid"u8) || key.SequenceEqual("PxSD"u8));
            long bLen;
            int hLen;
            if (is64)
            {
                if (p + 16 > extra.Length) break;
                bLen = (long)BinaryPrimitives.ReadUInt64BigEndian(extra.Slice(p + 8, 8));
                hLen = 16;
            }
            else
            {
                bLen = BinaryPrimitives.ReadUInt32BigEndian(extra.Slice(p + 8, 4));
                hLen = 12;
            }
            int remAfterHdr = extra.Length - (p + hLen);
            if (bLen < 0 || bLen > remAfterHdr) break;
            ReadOnlySpan<byte> payload = extra.Slice(p + hLen, (int)bLen);

            if (key.SequenceEqual("luni"u8) && payload.Length >= 4)
            {
                uint charCount = BinaryPrimitives.ReadUInt32BigEndian(payload[..4]);
                int byteLen = (int)Math.Min((long)charCount * 2, payload.Length - 4);
                if (byteLen > 0)
                    name = Encoding.BigEndianUnicode.GetString(payload.Slice(4, byteLen)).TrimEnd('\0');
            }
            else if ((key.SequenceEqual("lsct"u8) || key.SequenceEqual("lsdk"u8)) && payload.Length >= 4)
            {
                uint divType = BinaryPrimitives.ReadUInt32BigEndian(payload[..4]);
                if (divType is 1 or 2) isGroupStart = true;
                else if (divType == 3) isGroupEnd = true;
                if (payload.Length >= 12 && payload.Slice(4, 4).SequenceEqual("8BIM"u8))
                    blend = ParseBlendMode(payload.Slice(8, 4), out blendKey);
            }

            long remAfter = remAfterHdr - bLen;
            long padAdd = bLen & 1;
            p += hLen + (int)bLen + (int)Math.Min(padAdd, remAfter);
        }
    }

    private static void ParseImageResources(
        ReadOnlySpan<byte> res, out ColorSpace colorSpace, out float hDpi, out float vDpi, out int transIdx)
    {
        colorSpace = ColorSpace.Srgb;
        hDpi = 72f;
        vDpi = 72f;
        transIdx = -1;
        int p = 0;
        while (p + 10 <= res.Length)
        {
            if (!res.Slice(p, 4).SequenceEqual("8BIM"u8)) break;
            ushort resId = BinaryPrimitives.ReadUInt16BigEndian(res.Slice(p + 4, 2));
            byte nameLen = res[p + 6];
            int paddedName = ((1 + nameLen) + 1) & ~1;
            int sizePos = p + 6 + paddedName;
            if (sizePos + 4 > res.Length) break;
            uint dataLen = BinaryPrimitives.ReadUInt32BigEndian(res.Slice(sizePos, 4));
            int dataStart = sizePos + 4;
            if (dataLen > (uint)(res.Length - dataStart)) break;
            ReadOnlySpan<byte> payload = res.Slice(dataStart, (int)dataLen);

            if (resId == 0x040F && payload.Length > 0 &&
                ColorSpace.TryFromIccProfile(payload, out ColorSpace? parsedCs) && parsedCs is not null)
            {
                colorSpace = parsedCs;
            }
            else if (resId == 0x03ED && payload.Length >= 16)
            {
                uint hFixed = BinaryPrimitives.ReadUInt32BigEndian(payload[..4]);
                uint vFixed = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(8, 4));
                if (hFixed > 0) hDpi = hFixed / 65536f;
                if (vFixed > 0) vDpi = vFixed / 65536f;
            }
            else if (resId == 0x0417 && payload.Length >= 2)
            {
                ushort idx = BinaryPrimitives.ReadUInt16BigEndian(payload[..2]);
                if (idx < 256) transIdx = idx;
            }

            uint paddedData = (dataLen + 1u) & ~1u;
            p = dataStart + (int)Math.Min(paddedData, (uint)(res.Length - dataStart));
        }
    }
}
