namespace Morion.Graphics.Codecs.Av1;

/// <summary>AV1 區塊尺寸（對標 <c>dav1d</c> <c>enum BlockSize</c>）。</summary>
internal enum Av1BlockSize : byte
{
    Block128x128 = 0,
    Block128x64 = 1,
    Block64x128 = 2,
    Block64x64 = 3,
    Block64x32 = 4,
    Block64x16 = 5,
    Block32x64 = 6,
    Block32x32 = 7,
    Block32x16 = 8,
    Block32x8 = 9,
    Block16x64 = 10,
    Block16x32 = 11,
    Block16x16 = 12,
    Block16x8 = 13,
    Block16x4 = 14,
    Block8x32 = 15,
    Block8x16 = 16,
    Block8x8 = 17,
    Block8x4 = 18,
    Block4x16 = 19,
    Block4x8 = 20,
    Block4x4 = 21,
    Count = 22
}

/// <summary>AV1 分割階層（對標 <c>dav1d</c> <c>enum BlockLevel</c>）。</summary>
internal enum Av1BlockLevel : byte
{
    Level128 = 0,
    Level64 = 1,
    Level32 = 2,
    Level16 = 3,
    Level8 = 4,
    Count = 5
}

/// <summary>AV1 分割類型（對標 <c>dav1d</c> <c>enum BlockPartition</c>）。</summary>
internal enum Av1Partition : byte
{
    None = 0,
    Horz = 1,
    Vert = 2,
    Split = 3,
    HorzA = 4,   // PARTITION_T_TOP_SPLIT
    HorzB = 5,   // PARTITION_T_BOTTOM_SPLIT
    VertA = 6,   // PARTITION_T_LEFT_SPLIT
    VertB = 7,   // PARTITION_T_RIGHT_SPLIT
    Horz4 = 8,
    Vert4 = 9,
    Count = 10
}

#pragma warning disable CA1069 // AV1 / dav1d 規格保留之故意列舉別名（SquareCount/WhtWht/Cfl/LeftDc/TopDc/Dc128）
/// <summary>AV1 變換尺寸（對標 <c>dav1d</c> <c>enum (Rect)TxfmSize</c>）。</summary>
internal enum Av1TxSize : byte
{
    Tx4x4 = 0,
    Tx8x8 = 1,
    Tx16x16 = 2,
    Tx32x32 = 3,
    Tx64x64 = 4,
    Tx4x8 = 5,
    Tx8x4 = 6,
    Tx8x16 = 7,
    Tx16x8 = 8,
    Tx16x32 = 9,
    Tx32x16 = 10,
    Tx32x64 = 11,
    Tx64x32 = 12,
    Tx4x16 = 13,
    Tx16x4 = 14,
    Tx8x32 = 15,
    Tx32x8 = 16,
    Tx16x64 = 17,
    Tx64x16 = 18,
    Count = 19,
    SquareCount = 5
}

/// <summary>AV1 變換類型（對標 <c>dav1d</c> <c>enum TxfmType</c>）。</summary>
internal enum Av1TxType : byte
{
    DctDct = 0,
    AdstDct = 1,
    DctAdst = 2,
    AdstAdst = 3,
    FlipAdstDct = 4,
    DctFlipAdst = 5,
    FlipAdstFlipAdst = 6,
    AdstFlipAdst = 7,
    FlipAdstAdst = 8,
    Idtx = 9,
    VDct = 10,
    HDct = 11,
    VAdst = 12,
    HAdst = 13,
    VFlipAdst = 14,
    HFlipAdst = 15,
    Count = 16,
    WhtWht = 16
}

/// <summary>AV1 係數掃描類別。</summary>
internal enum Av1TxClass : byte
{
    TwoD = 0,
    Horz = 1,
    Vert = 2
}

/// <summary>AV1 幀內預測模式（對標 <c>dav1d</c> <c>enum IntraPredMode</c>）。</summary>
internal enum Av1IntraMode : byte
{
    Dc = 0,
    Vert = 1,
    Horz = 2,
    D45 = 3,    // DIAG_DOWN_LEFT_PRED
    D135 = 4,   // DIAG_DOWN_RIGHT_PRED
    D113 = 5,   // VERT_RIGHT_PRED
    D157 = 6,   // HOR_DOWN_PRED
    D203 = 7,   // HOR_UP_PRED
    D67 = 8,    // VERT_LEFT_PRED
    Smooth = 9,
    SmoothV = 10,
    SmoothH = 11,
    Paeth = 12,
    LumaCount = 13,
    Cfl = 13,
    UvCount = 14,
    LeftDc = 3,
    TopDc = 4,
    Dc128 = 5
}
#pragma warning restore CA1069

/// <summary>AV1 幀型別。</summary>
internal enum Av1FrameType : byte
{
    KeyFrame = 0,
    InterFrame = 1,
    IntraOnlyFrame = 2,
    SwitchFrame = 3
}

/// <summary>AV1 變換模式。</summary>
internal enum Av1TxMode : byte
{
    Only4x4 = 0,
    Largest = 1,
    Select = 2
}

/// <summary>AV1 迴圈還原類型。</summary>
internal enum Av1RestorationType : byte
{
    None = 0,
    Switchable = 1,
    Wiener = 2,
    Sgrproj = 3
}

/// <summary>AV1 遞迴濾波幀內預測模式。</summary>
internal enum Av1FilterIntraMode : byte
{
    Dc = 0,
    Vert = 1,
    Horz = 2,
    D157 = 3,
    Paeth = 4,
    Count = 5
}

/// <summary>AV1 變換尺寸中繼資料。</summary>
internal readonly record struct Av1TxDim(
    byte W, byte H, byte LogW, byte LogH, byte MinLog, byte MaxLog, byte Sub, byte Ctx);

/// <summary>AV1 迴圈還原單元參數。</summary>
internal struct Av1RestorationUnit
{
    public Av1RestorationType Type;
    public short FilterH0;
    public short FilterH1;
    public short FilterH2;
    public short FilterV0;
    public short FilterV1;
    public short FilterV2;
    public byte SgrIdx;
    public short SgrX0;
    public short SgrX1;
}

/// <summary>AV1 運動向量（1/8 像素精度格式）。</summary>
internal struct Av1Mv : IEquatable<Av1Mv>
{
    public short Y;
    public short X;

    public readonly bool IsZero => Y == 0 && X == 0;
    public readonly bool Equals(Av1Mv other) => Y == other.Y && X == other.X;
    public override readonly bool Equals(object? obj) => obj is Av1Mv other && Equals(other);
    public override readonly int GetHashCode() => (Y << 16) ^ (ushort)X;
}

/// <summary>AV1 內插濾波器模式（對標 <c>dav1d FilterMode</c>）。</summary>
internal enum Av1FilterMode : byte
{
    Regular = 0,
    Smooth = 1,
    Sharp = 2,
    Bilinear = 3,
    Switchable = 4
}

/// <summary>AV1 單參考幀間預測模式（對標 <c>dav1d InterPredMode</c>）。</summary>
internal enum Av1InterMode : byte
{
    NearestMv = 0,
    NearMv = 1,
    GlobalMv = 2,
    NewMv = 3
}

/// <summary>AV1 複合參考混合類型（對標 <c>dav1d CompInterType</c>）。</summary>
internal enum Av1CompType : byte
{
    None = 0,
    WeightedAvg = 1,
    Avg = 2,
    Seg = 3,
    Wedge = 4
}

/// <summary>AV1 Inter 運動模式（對標 <c>dav1d MotionMode</c>）。</summary>
internal enum Av1MotionMode : byte
{
    Translation = 0,
    Obmc = 1,
    Warp = 2
}

/// <summary>AV1 InterIntra 預測類型（對標 <c>dav1d InterIntraType</c>）。</summary>
internal enum Av1InterIntraType : byte
{
    None = 0,
    Blend = 1,
    Wedge = 2
}

/// <summary>AV1 仿射扭曲模型類型（對標 <c>dav1d WarpedMotionType</c>）。</summary>
internal enum Av1WarpType : byte
{
    Identity = 0,
    Translation = 1,
    RotZoom = 2,
    Affine = 3
}

/// <summary>AV1 Global/Local 仿射扭曲參數（對標 <c>dav1d WarpedMotionParams</c>）。</summary>
internal struct Av1WarpParams
{
    public Av1WarpType Type;
    public int M0, M1, M2, M3, M4, M5;
    public short Alpha, Beta, Gamma, Delta;
    public bool Invalid;
}

/// <summary>AV1 參考幀縮放比例參數（14-bit 固定點步進）。</summary>
internal struct Av1RefScale
{
    public int ScaleX;
    public int ScaleY;
    public int StepX;
    public int StepY;
    public bool IsScaled => ScaleX != 0 || ScaleY != 0;
}

/// <summary>AV1 候選參考運動向量（供 <c>find_mv_stack</c> 回傳）。</summary>
internal struct Av1RefMvCandidate
{
    public Av1Mv Mv0;
    public Av1Mv Mv1;
    public int Weight;
}

/// <summary>AV1 8×8 時域運動向量儲存單位（寫入 DPB 供後續幀 MFMV 投影）。</summary>
internal struct Av1TemporalMv
{
    public Av1Mv Mv;
    public sbyte Ref; // 0 = Intra, 1..7 = Last..AltRef
}

/// <summary>AV1 規格常用位元常數與輔助推導函式。</summary>
internal static class Av1Constants
{
    public const int MaxSegments = 8;
    public const int SegLvlAltQ = 0;
    public const int SegLvlAltLfYV = 1;
    public const int SegLvlAltLfYH = 2;
    public const int SegLvlAltLfU = 3;
    public const int SegLvlAltLfV = 4;
    public const int SegLvlRefFrame = 5;
    public const int SegLvlSkip = 6;
    public const int SegLvlGlobalMv = 7;
    public const int SegLvlMax = 8;

    public const int IntraFrame = 0;
    public const int LastFrame = 1;
    public const int Last2Frame = 2;
    public const int Last3Frame = 3;
    public const int GoldenFrame = 4;
    public const int BwdRefFrame = 5;
    public const int AltRef2Frame = 6;
    public const int AltRefFrame = 7;
    public const int PrimaryRefNone = 7;
    public const int RefScaleShift = 14;
    public const int RefScaleOne = 1 << RefScaleShift;
    public const int SuperresScaleBits = 3;
    public const int SuperresNum = 8;
    public const int SuperresDenomMin = 9;
    public const int MaxTileWidth = 4096;
    public const int MaxTileArea = 4096 * 2304;
    public const int MaxTileRows = 64;
    public const int MaxTileCols = 64;
    public const int CdefVeryLarge = 0x4000;
    public const int RestorationTileSizeMax = 256;
    public const int MaxLoopFilter = 63;

    /// <summary>AV1 §5.9.2 <c>get_relative_dist(a, b)</c>。</summary>
    public static int GetRelativeDist(int a, int b, int orderHintBits)
    {
        if (orderHintBits == 0) return 0;
        int diff = a - b;
        int m = 1 << (orderHintBits - 1);
        return (diff & (m - 1)) - (diff & m);
    }

    public static int ClipS16(int v) => Math.Clamp(v, short.MinValue, short.MaxValue);

    public const uint WedgeAllowedMask =
        (1u << (int)Av1BlockSize.Block32x32) |
        (1u << (int)Av1BlockSize.Block32x16) |
        (1u << (int)Av1BlockSize.Block32x8) |
        (1u << (int)Av1BlockSize.Block16x32) |
        (1u << (int)Av1BlockSize.Block16x16) |
        (1u << (int)Av1BlockSize.Block16x8) |
        (1u << (int)Av1BlockSize.Block8x32) |
        (1u << (int)Av1BlockSize.Block8x16) |
        (1u << (int)Av1BlockSize.Block8x8);

    public const uint InterIntraAllowedMask =
        (1u << (int)Av1BlockSize.Block32x32) |
        (1u << (int)Av1BlockSize.Block32x16) |
        (1u << (int)Av1BlockSize.Block16x32) |
        (1u << (int)Av1BlockSize.Block16x16) |
        (1u << (int)Av1BlockSize.Block16x8) |
        (1u << (int)Av1BlockSize.Block8x16) |
        (1u << (int)Av1BlockSize.Block8x8);

    public const uint CflAllowedMask =
        (1u << (int)Av1BlockSize.Block32x32) |
        (1u << (int)Av1BlockSize.Block32x16) |
        (1u << (int)Av1BlockSize.Block32x8) |
        (1u << (int)Av1BlockSize.Block16x32) |
        (1u << (int)Av1BlockSize.Block16x16) |
        (1u << (int)Av1BlockSize.Block16x8) |
        (1u << (int)Av1BlockSize.Block16x4) |
        (1u << (int)Av1BlockSize.Block8x32) |
        (1u << (int)Av1BlockSize.Block8x16) |
        (1u << (int)Av1BlockSize.Block8x8) |
        (1u << (int)Av1BlockSize.Block8x4) |
        (1u << (int)Av1BlockSize.Block4x16) |
        (1u << (int)Av1BlockSize.Block4x8) |
        (1u << (int)Av1BlockSize.Block4x4);

    public static int GetQCatIndex(int baseQIdx) =>
        baseQIdx <= 20 ? 0 : baseQIdx <= 60 ? 1 : baseQIdx <= 120 ? 2 : 3;

    public static int FloorLog2(int x) =>
        x <= 0 ? 0 : 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)x);

    public static int CeilLog2(int x) =>
        x <= 1 ? 0 : 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)(x - 1));

    public static int TileLog2(int blkSize, int target)
    {
        int k = 0;
        while ((blkSize << k) < target) k++;
        return k;
    }

    public static bool IsDirectionalMode(int mode) =>
        mode >= (int)Av1IntraMode.D45 && mode <= (int)Av1IntraMode.D67;

    public static int ClipBitDepth(int value, int maxSample) =>
        value < 0 ? 0 : (value > maxSample ? maxSample : value);

    public static int RoundShift(int value, int bits) =>
        bits <= 0 ? value : (value + (1 << (bits - 1))) >> bits;

    public static int RoundShift(long value, int bits) =>
        bits <= 0 ? (int)value : (int)((value + (1L << (bits - 1))) >> bits);

    /// <summary>AV1 §7.12.3 量化矩陣階層對映。</summary>
    public static int GetQmLevel(int qIndex, int minQm, int maxQm) =>
        minQm + ((qIndex * (maxQm - minQm + 1)) >> 8);
}
