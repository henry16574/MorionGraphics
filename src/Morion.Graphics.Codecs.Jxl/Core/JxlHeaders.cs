namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>ISO/IEC 18181-1 §E.1 SizeHeader.</summary>
internal readonly struct JxlSizeHeader
{
    public readonly int Width;
    public readonly int Height;

    public JxlSizeHeader(int width, int height)
    {
        Width = width;
        Height = height;
    }

    public static bool TryRead(ref JxlBitReader br, out JxlSizeHeader header)
    {
        header = default;
        bool div8 = br.ReadBool();
        long h = div8 ? ((long)br.ReadBits(5) + 1L) * 8L : 1L + br.ReadU32(0, 9, 0, 13, 0, 18, 0, 30);
        int ratio = (int)br.ReadBits(3);
        long w = ratio switch
        {
            0 => div8 ? ((long)br.ReadBits(5) + 1L) * 8L : 1L + br.ReadU32(0, 9, 0, 13, 0, 18, 0, 30),
            1 => h,
            2 => h * 12 / 10,
            3 => h * 4 / 3,
            4 => h * 3 / 2,
            5 => h * 16 / 9,
            6 => h * 5 / 4,
            _ => h * 2
        };
        if (br.HasError || w <= 0 || h <= 0 || w * h > Morion.Graphics.Imaging.RgbaImage.MaxPixelCount)
            return false;
        header = new JxlSizeHeader((int)w, (int)h);
        return true;
    }

    public static void Write(JxlBitWriter bw, int width, int height)
    {
        bool div8 = width % 8 == 0 && height % 8 == 0 && width <= 256 && height <= 256;
        bw.WriteBool(div8);
        if (div8)
        {
            bw.WriteBits((uint)((height / 8) - 1), 5);
            if (width == height)
            {
                bw.WriteBits(1, 3);
            }
            else
            {
                bw.WriteBits(0, 3);
                bw.WriteBits((uint)((width / 8) - 1), 5);
            }
        }
        else
        {
            bw.WriteU32((uint)(height - 1), 0, 9, 0, 13, 0, 18, 0, 30);
            bw.WriteBits(0, 3);
            bw.WriteU32((uint)(width - 1), 0, 9, 0, 13, 0, 18, 0, 30);
        }
    }
}

internal enum JxlExtraChannelType : uint
{
    Alpha = 0,
    Depth = 1,
    SpotColor = 2,
    SelectionMask = 3,
    Black = 4,
    Cfa = 5,
    Thermal = 6,
    NonOptional = 15,
    Optional = 16
}

internal sealed class JxlExtraChannelInfo
{
    public JxlExtraChannelType Type;
    public int BitsPerSample = 8;
    public int ExpBits;
    public int DimShift;
    public string Name = string.Empty;
    public bool AlphaAssociated;
    public uint CfaChannel;
    public float[] SpotColor = new float[4];

    public static bool TryRead(ref JxlBitReader br, out JxlExtraChannelInfo info)
    {
        info = new JxlExtraChannelInfo();
        bool dAlpha = br.ReadBool();
        if (dAlpha)
        {
            info.Type = JxlExtraChannelType.Alpha;
            info.BitsPerSample = 8;
            info.ExpBits = 0;
            info.DimShift = 0;
            info.AlphaAssociated = false;
            return !br.HasError;
        }
        info.Type = (JxlExtraChannelType)br.ReadEnum();
        ReadBitDepth(ref br, out info.BitsPerSample, out info.ExpBits);
        info.DimShift = (int)br.ReadU32(0, 0, 3, 0, 4, 0, 1, 3);
        int nameLen = (int)br.ReadU32(0, 0, 0, 4, 16, 5, 48, 10);
        if (nameLen > 0)
            info.Name = System.Text.Encoding.UTF8.GetString(br.ReadBytesAligned(nameLen));
        if (info.Type == JxlExtraChannelType.Alpha)
            info.AlphaAssociated = br.ReadBool();
        else if (info.Type == JxlExtraChannelType.SpotColor)
            for (int i = 0; i < 4; i++) info.SpotColor[i] = br.ReadF16();
        else if (info.Type == JxlExtraChannelType.Cfa)
            info.CfaChannel = br.ReadU32(1, 0, 0, 2, 3, 4, 19, 8);
        return !br.HasError;
    }

    public static bool ReadBitDepth(ref JxlBitReader br, out int bitsPerSample, out int expBits)
    {
        bool floatSample = br.ReadBool();
        if (floatSample)
        {
            bitsPerSample = (int)br.ReadU32(32, 0, 16, 0, 24, 0, 1, 6);
            expBits = (int)br.ReadBits(4) + 1;
        }
        else
        {
            bitsPerSample = (int)br.ReadU32(8, 0, 10, 0, 12, 0, 1, 6);
            expBits = 0;
        }
        return !br.HasError;
    }
}

internal enum JxlColorSpace : uint { Rgb = 0, Gray = 1, Xyb = 2, Unknown = 3 }
internal enum JxlWhitePoint : uint { D65 = 1, Custom = 2, E = 10, Dci = 11 }
internal enum JxlPrimaries : uint { Srgb = 1, Custom = 2, Bt2100 = 9, P3 = 11 }
internal enum JxlTransferFunction : uint { Bt709 = 1, Unknown = 2, Linear = 8, Srgb = 13, Pq = 16, Dci = 17, Hlg = 18 }

internal sealed class JxlColourEncoding
{
    public bool WantIcc;
    public JxlColorSpace ColorSpace = JxlColorSpace.Rgb;
    public JxlWhitePoint WhitePoint = JxlWhitePoint.D65;
    public JxlPrimaries Primaries = JxlPrimaries.Srgb;
    public JxlTransferFunction TransferFunction = JxlTransferFunction.Srgb;
    public bool HaveGamma;
    public float Gamma;
    public uint RenderingIntent = 1; // Relative

    public float WhiteX = 0.3127f, WhiteY = 0.3290f;
    public static readonly JxlColourEncoding DefaultSrgb = new();

    public float[] PrimariesXy = [0.64f, 0.33f, 0.30f, 0.60f, 0.15f, 0.06f];

    public static bool TryRead(ref JxlBitReader br, out JxlColourEncoding ce)
    {
        if (br.ReadBool()) // all_default = sRGB
        {
            ce = DefaultSrgb;
            return !br.HasError;
        }
        ce = new JxlColourEncoding();
        ce.WantIcc = br.ReadBool();
        ce.ColorSpace = (JxlColorSpace)br.ReadEnum();
        if (!ce.WantIcc)
        {
            if (ce.ColorSpace != JxlColorSpace.Xyb)
            {
                ce.WhitePoint = (JxlWhitePoint)br.ReadEnum();
                if (ce.WhitePoint == JxlWhitePoint.Custom)
                {
                    ce.WhiteX = JxlMath.UnpackSigned(br.ReadU32(0, 19, 524288, 19, 1048576, 20, 2097152, 21)) * 1e-6f;
                    ce.WhiteY = JxlMath.UnpackSigned(br.ReadU32(0, 19, 524288, 19, 1048576, 20, 2097152, 21)) * 1e-6f;
                }
                if (ce.ColorSpace != JxlColorSpace.Gray)
                {
                    ce.Primaries = (JxlPrimaries)br.ReadEnum();
                    if (ce.Primaries == JxlPrimaries.Custom)
                    {
                        for (int i = 0; i < 6; i++)
                            ce.PrimariesXy[i] = JxlMath.UnpackSigned(br.ReadU32(0, 19, 524288, 19, 1048576, 20, 2097152, 21)) * 1e-6f;
                    }
                }
            }
            ce.HaveGamma = br.ReadBool();
            if (ce.HaveGamma)
                ce.Gamma = br.ReadBits(24) * 1e-7f;
            else
                ce.TransferFunction = (JxlTransferFunction)br.ReadEnum();
            ce.RenderingIntent = br.ReadEnum();
        }
        return !br.HasError;
    }
}

internal sealed class JxlOpsinInverseMatrix
{
    public static readonly JxlOpsinInverseMatrix DefaultInstance = new();

    public float[] InvMat =
    [
        11.031566901960783f, -9.866943921568629f, -0.16462299647058826f,
        -3.254147380392157f, 4.418770392156863f, -0.16462299647058826f,
        -3.6588512862745097f, 2.7129230470588235f, 1.9459282392156863f
    ];

    public float[] OpsinBias =
    [
        -0.0037930732552754493f,
        -0.0037930732552754493f,
        -0.0037930732552754493f
    ];

    public float[] QuantBias =
    [
        1.0f - 0.05465007330715401f,
        1.0f - 0.07005449891748593f,
        1.0f - 0.049935103337343655f,
        0.145f
    ];

    public static bool TryRead(ref JxlBitReader br, out JxlOpsinInverseMatrix mat)
    {
        if (br.ReadBool()) // all_default
        {
            mat = DefaultInstance;
            return !br.HasError;
        }
        mat = new JxlOpsinInverseMatrix();
        for (int i = 0; i < 9; i++) mat.InvMat[i] = br.ReadF16();
        for (int i = 0; i < 3; i++) mat.OpsinBias[i] = br.ReadF16();
        for (int i = 0; i < 4; i++) mat.QuantBias[i] = br.ReadF16();
        return !br.HasError;
    }
}

internal sealed class JxlAnimationHeader
{
    public static readonly JxlAnimationHeader DefaultInstance = new();

    public uint TpsNumerator = 10;
    public uint TpsDenominator = 1;
    public uint NumLoops;
    public bool HaveTimecodes;

    public static bool TryRead(ref JxlBitReader br, out JxlAnimationHeader anim)
    {
        anim = new JxlAnimationHeader
        {
            TpsNumerator = br.ReadU32(100, 0, 1000, 0, 1, 10, 1, 30),
            TpsDenominator = br.ReadU32(1, 0, 1001, 0, 1, 8, 1, 10),
            NumLoops = br.ReadU32(0, 0, 0, 3, 0, 16, 0, 32),
            HaveTimecodes = br.ReadBool()
        };
        return !br.HasError;
    }

    public int DurationMs(uint durationTicks)
    {
        if (TpsNumerator == 0) return 0;
        double seconds = (double)durationTicks * TpsDenominator / TpsNumerator;
        return (int)Math.Round(seconds * 1000.0);
    }
}

/// <summary>ISO/IEC 18181-1 §E.2 ImageMetadata.</summary>
internal sealed class JxlImageMetadata
{
    private static readonly List<JxlExtraChannelInfo> EmptyExtraChannels = new(0);
    public static readonly JxlImageMetadata DefaultInstance = new() { AllDefault = true };

    public bool AllDefault;
    public bool ExtraFields;
    public int Orientation = 1;
    public bool HaveIntrinsicSize;
    public int IntrinsicWidth;
    public int IntrinsicHeight;
    public bool HavePreview;
    public bool HaveAnimation;
    public JxlAnimationHeader Animation = JxlAnimationHeader.DefaultInstance;
    public int BitsPerSample = 8;
    public int ExpBits;
    public bool Modular16BitBufferSufficient = true;
    public List<JxlExtraChannelInfo> ExtraChannels = EmptyExtraChannels;
    public bool XybEncoded = true;
    public JxlColourEncoding ColourEncoding = JxlColourEncoding.DefaultSrgb;
    public float IntensityTarget = 255f;
    public float MinNits;
    public bool RelativeToMaxDisplay;
    public float LinearBelow;
    public ulong Extensions;
    public bool DefaultM = true;
    public JxlOpsinInverseMatrix OpsinInverseMatrix = JxlOpsinInverseMatrix.DefaultInstance;
    public int CwMask;
    public int[] Up2Weights = [];
    public int[] Up4Weights = [];
    public int[] Up8Weights = [];
    public byte[]? IccProfile;

    public int AlphaChannelIndex
    {
        get
        {
            for (int i = 0; i < ExtraChannels.Count; i++)
                if (ExtraChannels[i].Type == JxlExtraChannelType.Alpha) return i;
            return -1;
        }
    }

    public int ColorChannelCount => ColourEncoding.ColorSpace == JxlColorSpace.Gray ? 1 : 3;

    public static bool TryRead(ref JxlBitReader br, out JxlImageMetadata meta)
    {
        if (br.ReadBool())
        {
            meta = DefaultInstance;
            return !br.HasError;
        }
        meta = new JxlImageMetadata();

        meta.ExtraFields = br.ReadBool();
        if (meta.ExtraFields)
        {
            meta.Orientation = (int)br.ReadBits(3) + 1;
            meta.HaveIntrinsicSize = br.ReadBool();
            if (meta.HaveIntrinsicSize)
            {
                if (!JxlSizeHeader.TryRead(ref br, out JxlSizeHeader isz)) return false;
                meta.IntrinsicWidth = isz.Width;
                meta.IntrinsicHeight = isz.Height;
            }
            meta.HavePreview = br.ReadBool();
            if (meta.HavePreview)
            {
                // PreviewHeader (same as SizeHeader with smaller ranges)
                if (!SkipPreviewHeader(ref br)) return false;
            }
            meta.HaveAnimation = br.ReadBool();
            if (meta.HaveAnimation)
            {
                if (!JxlAnimationHeader.TryRead(ref br, out meta.Animation)) return false;
            }
        }

        if (!JxlExtraChannelInfo.ReadBitDepth(ref br, out meta.BitsPerSample, out meta.ExpBits))
            return false;
        meta.Modular16BitBufferSufficient = br.ReadBool();

        uint numExtra = br.ReadU32(0, 0, 1, 0, 2, 4, 1, 12);
        if (numExtra > 4096) return false;
        if (numExtra > 0)
        {
            meta.ExtraChannels = new List<JxlExtraChannelInfo>((int)numExtra);
            for (uint i = 0; i < numExtra; i++)
            {
                if (!JxlExtraChannelInfo.TryRead(ref br, out JxlExtraChannelInfo eci)) return false;
                meta.ExtraChannels.Add(eci);
            }
        }

        meta.XybEncoded = br.ReadBool();
        if (!JxlColourEncoding.TryRead(ref br, out meta.ColourEncoding)) return false;

        if (meta.ExtraFields)
        {
            // ToneMapping
            if (!br.ReadBool()) // not all_default
            {
                meta.IntensityTarget = br.ReadF16();
                meta.MinNits = br.ReadF16();
                meta.RelativeToMaxDisplay = br.ReadBool();
                meta.LinearBelow = br.ReadF16();
            }
        }

        meta.Extensions = br.ReadU64();
        if (meta.Extensions != 0)
        {
            if (!SkipExtensions(ref br, meta.Extensions)) return false;
        }

        // TransformData (default_m + opsin_inverse_matrix + cw_mask + up weights)
        meta.DefaultM = br.ReadBool();
        if (!meta.DefaultM)
        {
            if (!JxlOpsinInverseMatrix.TryRead(ref br, out meta.OpsinInverseMatrix)) return false;
            meta.CwMask = (int)br.ReadBits(3);
            if ((meta.CwMask & 1) != 0)
            {
                meta.Up2Weights = new int[15];
                for (int i = 0; i < 15; i++) _ = br.ReadF16();
            }
            if ((meta.CwMask & 2) != 0)
            {
                meta.Up4Weights = new int[55];
                for (int i = 0; i < 55; i++) _ = br.ReadF16();
            }
            if ((meta.CwMask & 4) != 0)
            {
                meta.Up8Weights = new int[210];
                for (int i = 0; i < 210; i++) _ = br.ReadF16();
            }
        }

        // Note: if extra_fields && have_preview, preview frame follows ZeroPadToByte and ICC
        return !br.HasError;
    }

    private static bool SkipPreviewHeader(ref JxlBitReader br)
    {
        bool div8 = br.ReadBool();
        _ = div8 ? br.ReadBits(5) : br.ReadU32(1, 6, 65, 8, 321, 10, 1345, 12);
        int ratio = (int)br.ReadBits(3);
        if (ratio == 0)
            _ = div8 ? br.ReadBits(5) : br.ReadU32(1, 6, 65, 8, 321, 10, 1345, 12);
        return !br.HasError;
    }

    internal static bool SkipExtensions(ref JxlBitReader br, ulong extMask)
    {
        ulong[] lengths = new ulong[64];
        for (int i = 0; i < 64; i++)
        {
            if (((extMask >> i) & 1UL) != 0)
                lengths[i] = br.ReadU64();
        }
        for (int i = 0; i < 64; i++)
        {
            if (((extMask >> i) & 1UL) != 0)
            {
                if (lengths[i] > (ulong)Math.Max(0, br.BitsRemaining)) return false;
                br.SkipBits((int)lengths[i]);
            }
        }
        return !br.HasError;
    }
}

internal enum JxlFrameType : uint { RegularFrame = 0, LfFrame = 1, ReferenceOnly = 2, SkipProgressive = 3 }
internal enum JxlFrameEncoding : uint { VarDct = 0, Modular = 1 }
internal enum JxlBlendMode : uint { Replace = 0, Add = 1, Blend = 2, AlphaWeightedAdd = 3, Mul = 4 }

internal sealed class JxlBlendingInfo
{
    public static readonly JxlBlendingInfo DefaultReplace = new();

    public JxlBlendMode Mode = JxlBlendMode.Replace;
    public int AlphaChannel;
    public bool Clamp;
    public int Source;

    public static bool TryRead(int numExtraChannels, bool isFullFrame, ref JxlBitReader br, out JxlBlendingInfo info)
    {
        var mode = (JxlBlendMode)br.ReadU32(0, 0, 1, 0, 2, 0, 3, 2);
        int alphaCh = 0;
        if (numExtraChannels > 1 && (mode == JxlBlendMode.Blend || mode == JxlBlendMode.AlphaWeightedAdd))
            alphaCh = (int)br.ReadU32(0, 0, 1, 0, 2, 0, 3, 3);
        bool clamp = false;
        if (numExtraChannels > 0 && (mode == JxlBlendMode.Blend || mode == JxlBlendMode.AlphaWeightedAdd || mode == JxlBlendMode.Mul))
            clamp = br.ReadBool();
        int source = 0;
        if (!isFullFrame || mode != JxlBlendMode.Replace)
            source = (int)br.ReadBits(2);

        if (mode == JxlBlendMode.Replace && alphaCh == 0 && !clamp && source == 0)
        {
            info = DefaultReplace;
            return !br.HasError;
        }
        info = new JxlBlendingInfo { Mode = mode, AlphaChannel = alphaCh, Clamp = clamp, Source = source };
        return !br.HasError;
    }
}

internal sealed class JxlRestorationFilter
{
    public static readonly JxlRestorationFilter DefaultVarDct = new();
    public static readonly JxlRestorationFilter DefaultModular = new() { Gab = false, EpfIters = 0 };

    public bool AllDefault = true;
    public bool Gab = true;
    public bool GabCustom;
    public float GabXWeight1 = 0.115169525f;
    public float GabXWeight2 = 0.061248592f;
    public float GabYWeight1 = 0.115169525f;
    public float GabYWeight2 = 0.061248592f;
    public float GabBWeight1 = 0.115169525f;
    public float GabBWeight2 = 0.061248592f;
    public int EpfIters = 2;
    public bool EpfSharpCustom;
    public float[] EpfSharpLut = [0f, 1f / 7f, 2f / 7f, 3f / 7f, 4f / 7f, 5f / 7f, 6f / 7f, 1f];
    public bool EpfWeightCustom;
    public float[] EpfChannelScale = [40.0f, 5.0f, 3.5f];
    public float EpfPass1Zeroflush = 0.45f;
    public float EpfPass2Zeroflush = 0.6f;
    public bool EpfSigmaCustom;
    public float EpfQuantMul = 0.46f;
    public float EpfPass0SigmaScale = 0.9f;
    public float EpfPass2SigmaScale = 6.5f;
    public float EpfBorderSadMul = 2.0f / 3.0f;
    public float EpfSigmaForModular = 1.0f;
    public ulong Extensions;

    public static bool TryRead(JxlFrameEncoding encoding, ref JxlBitReader br, out JxlRestorationFilter rf)
    {
        if (br.ReadBool()) // AllDefault
        {
            rf = encoding == JxlFrameEncoding.Modular ? DefaultModular : DefaultVarDct;
            return !br.HasError;
        }
        rf = new JxlRestorationFilter { AllDefault = false };

        rf.Gab = br.ReadBool();
        if (rf.Gab)
        {
            rf.GabCustom = br.ReadBool();
            if (rf.GabCustom)
            {
                rf.GabXWeight1 = br.ReadF16();
                rf.GabXWeight2 = br.ReadF16();
                rf.GabYWeight1 = br.ReadF16();
                rf.GabYWeight2 = br.ReadF16();
                rf.GabBWeight1 = br.ReadF16();
                rf.GabBWeight2 = br.ReadF16();
            }
        }

        rf.EpfIters = (int)br.ReadBits(2);
        if (rf.EpfIters != 0)
        {
            if (encoding == JxlFrameEncoding.VarDct)
            {
                rf.EpfSharpCustom = br.ReadBool();
                if (rf.EpfSharpCustom)
                    for (int i = 0; i < 8; i++) rf.EpfSharpLut[i] = br.ReadF16();
            }
            rf.EpfWeightCustom = br.ReadBool();
            if (rf.EpfWeightCustom)
            {
                for (int i = 0; i < 3; i++) rf.EpfChannelScale[i] = br.ReadF16();
                rf.EpfPass1Zeroflush = br.ReadF16();
                rf.EpfPass2Zeroflush = br.ReadF16();
            }
            rf.EpfSigmaCustom = br.ReadBool();
            if (rf.EpfSigmaCustom)
            {
                if (encoding == JxlFrameEncoding.VarDct)
                    rf.EpfQuantMul = br.ReadF16();
                rf.EpfPass0SigmaScale = br.ReadF16();
                rf.EpfPass2SigmaScale = br.ReadF16();
                rf.EpfBorderSadMul = br.ReadF16();
            }
            if (encoding == JxlFrameEncoding.Modular)
                rf.EpfSigmaForModular = br.ReadF16();
        }

        rf.Extensions = br.ReadU64();
        if (rf.Extensions != 0 && !JxlImageMetadata.SkipExtensions(ref br, rf.Extensions))
            return false;
        return !br.HasError;
    }
}

/// <summary>ISO/IEC 18181-1 §F.1 FrameHeader.</summary>
internal sealed partial class JxlFrameHeader
{
    private static readonly int[] DefaultZero3 = [0, 0, 0];

    public const ulong FlagNoise = 1UL << 0;
    public const ulong FlagPatches = 1UL << 1;
    public const ulong FlagSplines = 1UL << 4;
    public const ulong FlagUseDcFrame = 1UL << 5;
    public const ulong FlagSkipAdaptiveLfSmoothing = 1UL << 7;

    public bool AllDefault;
    public JxlFrameType FrameType = JxlFrameType.RegularFrame;
    public JxlFrameEncoding Encoding = JxlFrameEncoding.VarDct;
    public ulong Flags;
    public bool DoYCbCr;
    public int[] JpegUpsampling = DefaultZero3;
    public int Upsampling = 1;
    public int[] EcUpsampling = [];
    public int GroupSizeShift = 1; // group_dim = 128 << shift (256 default)
    public int XqmScale = 2;
    public int BqmScale = 2;
    public int NumPasses = 1;
    public int NumDs;
    public int[] Shift = [];
    public int[] Downsample = [];
    public int[] LastPass = [];
    public int LfLevel;
    public bool HaveCrop;
    public int CropX0;
    public int CropY0;
    public int FrameWidth;
    public int FrameHeight;
    public JxlBlendingInfo BlendingInfo = JxlBlendingInfo.DefaultReplace;
    public JxlBlendingInfo[] EcBlendingInfo = [];
    public uint Duration;
    public uint Timecode;
    public bool IsLast = true;
    public int SaveAsReference;
    public bool SaveBeforeColorTransform;
    public string Name = string.Empty;
    public JxlRestorationFilter RestorationFilter = JxlRestorationFilter.DefaultVarDct;
    public ulong Extensions;

    public int GroupDim => 128 << GroupSizeShift;
    public int LfGroupDim => GroupDim << 3;
    public int ColorGroupDim => GroupDim;
    public int XSizeBlocks => JxlMath.DivCeil(EncodedWidth, 8);
    public int YSizeBlocks => JxlMath.DivCeil(EncodedHeight, 8);
    public int NumGroupsX => JxlMath.DivCeil(EncodedWidth, GroupDim);
    public int NumGroupsY => JxlMath.DivCeil(EncodedHeight, GroupDim);
    public int NumGroups => NumGroupsX * NumGroupsY;
    public int NumLfGroupsX => JxlMath.DivCeil(EncodedWidth, LfGroupDim);
    public int NumLfGroupsY => JxlMath.DivCeil(EncodedHeight, LfGroupDim);
    public int NumLfGroups => NumLfGroupsX * NumLfGroupsY;

    public int UpsampledWidth => FrameWidth;
    public int UpsampledHeight => FrameHeight;

    public int EncodedWidth => JxlMath.DivCeil(FrameWidth, Upsampling);
    public int EncodedHeight => JxlMath.DivCeil(FrameHeight, Upsampling);

    public bool HasNoise => (Flags & FlagNoise) != 0;
    public bool HasPatches => (Flags & FlagPatches) != 0;
    public bool HasSplines => (Flags & FlagSplines) != 0;
    public bool UseDcFrame => (Flags & FlagUseDcFrame) != 0;
    public bool SkipAdaptiveLfSmoothing => (Flags & FlagSkipAdaptiveLfSmoothing) != 0;

    public static bool TryRead(JxlSizeHeader imgSize, JxlImageMetadata meta, ref JxlBitReader br, out JxlFrameHeader fh)
    {
        fh = RentOrNew(imgSize, meta.ExtraChannels.Count);

        fh.AllDefault = br.ReadBool();
        if (fh.AllDefault)
        {
            fh.Encoding = JxlFrameEncoding.VarDct;
            fh.XqmScale = meta.XybEncoded ? 3 : 2;
            fh.BqmScale = 2;
            fh.RestorationFilter = JxlRestorationFilter.DefaultVarDct;
            return !br.HasError;
        }

        fh.FrameType = (JxlFrameType)br.ReadBits(2);
        fh.Encoding = (JxlFrameEncoding)br.ReadBits(1);
        fh.Flags = br.ReadU64();

        if (!meta.XybEncoded)
        {
            fh.DoYCbCr = br.ReadBool();
        }
        if (fh.DoYCbCr && (fh.Flags & FlagUseDcFrame) == 0)
        {
            fh.JpegUpsampling = new int[3];
            for (int i = 0; i < 3; i++) fh.JpegUpsampling[i] = (int)br.ReadBits(2);
        }

        if ((fh.Flags & FlagUseDcFrame) == 0)
        {
            fh.Upsampling = (int)br.ReadU32(1, 0, 2, 0, 4, 0, 8, 0);
            for (int i = 0; i < meta.ExtraChannels.Count; i++)
                fh.EcUpsampling[i] = (int)br.ReadU32(1, 0, 2, 0, 4, 0, 8, 0);
        }

        if (fh.Encoding == JxlFrameEncoding.Modular)
        {
            fh.GroupSizeShift = (int)br.ReadBits(2);
        }
        else if (meta.XybEncoded)
        {
            fh.XqmScale = (int)br.ReadBits(3);
            fh.BqmScale = (int)br.ReadBits(3);
        }

        if (fh.FrameType != JxlFrameType.ReferenceOnly)
        {
            fh.NumPasses = (int)br.ReadU32(1, 0, 2, 0, 3, 0, 4, 3);
            if (fh.NumPasses != 1)
            {
                fh.NumDs = (int)br.ReadU32(0, 0, 1, 0, 2, 0, 3, 1);
                fh.Shift = new int[fh.NumPasses - 1];
                for (int i = 0; i < fh.NumPasses - 1; i++)
                    fh.Shift[i] = (int)br.ReadBits(2);
                fh.Downsample = new int[fh.NumDs];
                for (int i = 0; i < fh.NumDs; i++)
                    fh.Downsample[i] = (int)br.ReadU32(1, 0, 2, 0, 4, 0, 8, 0);
                fh.LastPass = new int[fh.NumDs];
                for (int i = 0; i < fh.NumDs; i++)
                    fh.LastPass[i] = (int)br.ReadU32(0, 0, 1, 0, 2, 0, 0, 3);
            }
        }

        if (fh.FrameType == JxlFrameType.LfFrame)
        {
            fh.LfLevel = (int)br.ReadBits(2) + 1;
            int scale = 1 << (3 * fh.LfLevel);
            fh.FrameWidth = JxlMath.DivCeil(fh.FrameWidth, scale);
            fh.FrameHeight = JxlMath.DivCeil(fh.FrameHeight, scale);
        }
        else
        {
            fh.HaveCrop = br.ReadBool();
            if (fh.HaveCrop)
            {
                if (fh.FrameType != JxlFrameType.ReferenceOnly)
                {
                    fh.CropX0 = JxlMath.UnpackSigned(br.ReadU32(0, 8, 256, 11, 2304, 14, 18688, 30));
                    fh.CropY0 = JxlMath.UnpackSigned(br.ReadU32(0, 8, 256, 11, 2304, 14, 18688, 30));
                }
                fh.FrameWidth = (int)br.ReadU32(0, 8, 256, 11, 2304, 14, 18688, 30);
                fh.FrameHeight = (int)br.ReadU32(0, 8, 256, 11, 2304, 14, 18688, 30);
            }
        }

        if (fh.FrameWidth <= 0 || fh.FrameHeight <= 0 ||
            (long)fh.FrameWidth * fh.FrameHeight > Morion.Graphics.Imaging.RgbaImage.MaxPixelCount)
            return false;

        bool isFullFrame = !fh.HaveCrop || (fh.CropX0 == 0 && fh.CropY0 == 0 && fh.FrameWidth == imgSize.Width && fh.FrameHeight == imgSize.Height);
        bool normalFrame = fh.FrameType == JxlFrameType.RegularFrame || fh.FrameType == JxlFrameType.SkipProgressive;
        if (normalFrame)
        {
            if (!JxlBlendingInfo.TryRead(meta.ExtraChannels.Count, isFullFrame, ref br, out fh.BlendingInfo))
                return false;
            for (int i = 0; i < meta.ExtraChannels.Count; i++)
            {
                if (!JxlBlendingInfo.TryRead(meta.ExtraChannels.Count, isFullFrame, ref br, out fh.EcBlendingInfo[i]))
                    return false;
            }
            if (meta.HaveAnimation)
            {
                fh.Duration = br.ReadU32(0, 0, 1, 0, 0, 8, 0, 32);
                if (meta.Animation.HaveTimecodes)
                    fh.Timecode = br.ReadBits(32);
            }
            fh.IsLast = br.ReadBool();
        }
        else
        {
            fh.IsLast = false;
        }

        if (fh.FrameType != JxlFrameType.LfFrame && !fh.IsLast)
        {
            fh.SaveAsReference = (int)br.ReadBits(2);
        }

        if (fh.FrameType == JxlFrameType.ReferenceOnly || (fh.SaveAsReference != 0 && !fh.IsLast))
        {
            fh.SaveBeforeColorTransform = br.ReadBool();
        }
        else if (fh.HaveCrop && (fh.FrameType == JxlFrameType.RegularFrame || fh.FrameType == JxlFrameType.SkipProgressive))
        {
            // When full_frame is false and blending is used, save_before_color_transform isn't read unless ref/!is_last
        }

        int nameLen = (int)br.ReadU32(0, 0, 0, 4, 16, 5, 48, 10);
        if (nameLen > 0)
            fh.Name = System.Text.Encoding.UTF8.GetString(br.ReadBytesAligned(nameLen));

        if (!JxlRestorationFilter.TryRead(fh.Encoding, ref br, out fh.RestorationFilter))
            return false;

        fh.Extensions = br.ReadU64();
        if (fh.Extensions != 0 && !JxlImageMetadata.SkipExtensions(ref br, fh.Extensions))
            return false;

        // Note: ISO/IEC 18181-1 §F.4 TOC.permuted follows FrameHeader immediately (no byte padding before permuted!).
        return !br.HasError;
    }

    public int TotalSectionCount
    {
        get
        {
            if (NumPasses == 1 && NumGroups == 1)
                return 1;
            return 2 + NumLfGroups + (NumGroups * NumPasses);
        }
    }

    public int LfGlobalSection => NumPasses == 1 && NumGroups == 1 ? 0 : 0;
    public int LfGroupSection(int idx) => 1 + idx;
    public int HfGlobalSection => 1 + NumLfGroups;
    public int PassGroupSection(int pass, int group) => 2 + NumLfGroups + (pass * NumGroups) + group;

    public (int W, int H) GroupDimensions(int gx, int gy)
    {
        int w = Math.Min(GroupDim, EncodedWidth - (gx * GroupDim));
        int h = Math.Min(GroupDim, EncodedHeight - (gy * GroupDim));
        return (Math.Max(0, w), Math.Max(0, h));
    }
}

/// <summary>ISO/IEC 18181-1 §F.4 TOC &amp; §C.2.1 Lehmer permutation decoder.</summary>
internal partial struct JxlToc
{
    private static readonly int[] SingleZeroOffset = [0];

    public int[] Sizes;
    public int[] Offsets;
    public int[] Permutation;
    public int TotalSize;
    public int DataStartOffset;
    private bool _pooledSingle;

    public static bool TryRead(int numEntries, ref JxlBitReader br, out JxlToc toc, bool pooled = false)
    {
        toc = default;
        if (numEntries <= 0 || numEntries > 1_000_000) return false;

        bool permuted = br.ReadBool();
        if (!permuted)
        {
            br.JumpToByteBoundary();
            bool useSinglePool = pooled && numEntries == 1;
            int[] sizes = useSinglePool ? RentSingleSizeArray() : new int[numEntries];
            int[] offsets = numEntries == 1 ? SingleZeroOffset : new int[numEntries];
            int total = 0;
            for (int i = 0; i < numEntries; i++)
            {
                uint sz = br.ReadU32(0, 10, 1024, 14, 17408, 22, 4211712, 30);
                if (sz > int.MaxValue - total) { if (useSinglePool) ReturnSingleSizeArray(sizes); return false; }
                if (numEntries > 1) offsets[i] = total;
                sizes[i] = (int)sz;
                total += (int)sz;
            }
            br.JumpToByteBoundary();
            toc.Sizes = sizes;
            toc.Offsets = offsets;
            toc.Permutation = [];
            toc.TotalSize = total;
            toc.DataStartOffset = br.BytePosition;
            toc._pooledSingle = useSinglePool;
            return !br.HasError;
        }

        int[] perm = new int[numEntries];
        if (!TryDecodePermutation(numEntries, 0, ref br, perm))
            return false;

        br.JumpToByteBoundary();

        int[] rawSizes = new int[numEntries];
        int totalPerm = 0;
        for (int i = 0; i < numEntries; i++)
        {
            uint sz = br.ReadU32(0, 10, 1024, 14, 17408, 22, 4211712, 30);
            if (sz > int.MaxValue - totalPerm) return false;
            rawSizes[i] = (int)sz;
            totalPerm += (int)sz;
        }

        br.JumpToByteBoundary();
        int dataStart = br.BytePosition;

        int[] physOff = new int[numEntries];
        int curOff = 0;
        for (int p = 0; p < numEntries; p++)
        {
            physOff[p] = curOff;
            curOff += rawSizes[p];
        }

        int[] pSizes = new int[numEntries];
        int[] pOffsets = new int[numEntries];
        for (int i = 0; i < numEntries; i++)
        {
            int src = perm[i];
            if ((uint)src >= (uint)numEntries) return false;
            pOffsets[i] = physOff[src];
            pSizes[i] = rawSizes[src];
        }

        toc.Sizes = pSizes;
        toc.Offsets = pOffsets;
        toc.Permutation = perm;
        toc.TotalSize = totalPerm;
        toc.DataStartOffset = dataStart;
        return !br.HasError;
    }

    public static bool TryDecodePermutation(int size, int skip, ref JxlBitReader br, Span<int> output)
    {
        if (!JxlEntropyCode.TryDecode(8, ref br, out JxlEntropyCode code))
            return false;
        try
        {
            using var reader = new JxlSymbolReader(code, ref br);
            int end = (int)reader.ReadHybridUint(PermutationContext(size), ref br);
            if (end > size - skip) return false;

            int[] lehmer = new int[size];
            for (int i = skip; i < skip + end; i++)
            {
                int ctx = PermutationContext(i > skip ? lehmer[i - 1] : 0);
                uint v = reader.ReadHybridUint(ctx, ref br);
                if (v >= (uint)(size - i)) return false;
                lehmer[i] = (int)v;
            }
            if (!reader.CheckFinalState()) return false;

            var temp = new List<int>(size);
            for (int i = 0; i < size; i++) temp.Add(i);
            for (int i = 0; i < size; i++)
            {
                int idx = lehmer[i];
                output[i] = temp[idx];
                temp.RemoveAt(idx);
            }
            return !br.HasError;
        }
        finally
        {
            code.ReleasePooled();
        }
    }

    private static int PermutationContext(int x) => Math.Min(7, JxlMath.CeilLog2NonZero(x + 1));
}

/// <summary>ISO/IEC 18181-1 §B.5 compressed ICC profile reader/skipper.</summary>
internal static class JxlIccReader
{
    public static bool TryRead(ref JxlBitReader br, out byte[] iccProfile)
    {
        iccProfile = [];
        ulong encSize = br.ReadU64();
        if (encSize > 16UL * 1024UL * 1024UL) return false;
        if (encSize == 0) return true;

        if (!JxlEntropyCode.TryDecode(41, ref br, out JxlEntropyCode code))
            return false;
        try
        {
            using var reader = new JxlSymbolReader(code, ref br);
            byte[] data = new byte[(int)encSize];
            for (int i = 0; i < data.Length; i++)
            {
                int ctx = GetIccContext(i, data);
                uint v = reader.ReadHybridUint(ctx, ref br);
                if (v > 255) return false;
                data[i] = (byte)v;
            }
            if (!reader.CheckFinalState()) return false;
            iccProfile = data;
            return !br.HasError;
        }
        finally
        {
            code.ReleasePooled();
        }
    }

    private static int GetIccContext(int i, byte[] data)
    {
        if (i <= 128) return 0;
        int b1 = data[i - 1];
        int b2 = data[i - 2];
        int p1 = b1 switch
        {
            >= (byte)'a' and <= (byte)'z' => 0,
            >= (byte)'A' and <= (byte)'Z' => 0,
            >= (byte)'0' and <= (byte)'9' => 1,
            (byte)'.' or (byte)',' => 1,
            0 => 2,
            1 => 3,
            16 => 4,
            255 => 5,
            _ => 6
        };
        int p2 = b2 switch
        {
            >= (byte)'a' and <= (byte)'z' => 0,
            >= (byte)'A' and <= (byte)'Z' => 0,
            >= (byte)'0' and <= (byte)'9' => 1,
            (byte)'.' or (byte)',' => 1,
            0 => 2,
            1 => 3,
            16 => 4,
            255 => 5,
            _ => 6
        };
        return Math.Min(40, 1 + p1 + (p2 * 7));
    }
}
