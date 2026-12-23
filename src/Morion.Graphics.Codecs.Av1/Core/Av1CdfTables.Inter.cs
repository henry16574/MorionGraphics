// Auto-generated from dav1d 1.4.1 src/cdf.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
// Reverse CDF convention: cdf[i] = 32768 - P(x <= i)*32768, trailing slot = adaptation count (0).
namespace Morion.Graphics.Codecs.Av1;

internal static partial class Av1CdfTables
{
    public const int WedgeIdxOffset = 0;
    public const int WedgeIdxLength = 144;
    public const int CompInterModeOffset = 144;
    public const int CompInterModeLength = 64;
    public const int FilterOffset = 208;
    public const int FilterLength = 64;
    public const int MotionModeOffset = 272;
    public const int MotionModeLength = 88;
    public const int InterIntraModeOffset = 360;
    public const int InterIntraModeLength = 16;
    public const int InterIntraOffset = 376;
    public const int InterIntraLength = 14;
    public const int InterIntraWedgeOffset = 390;
    public const int InterIntraWedgeLength = 14;
    public const int NewMvModeOffset = 404;
    public const int NewMvModeLength = 12;
    public const int GlobalMvModeOffset = 416;
    public const int GlobalMvModeLength = 4;
    public const int RefMvModeOffset = 420;
    public const int RefMvModeLength = 12;
    public const int DrlBitOffset = 432;
    public const int DrlBitLength = 6;
    public const int IntraOffset = 438;
    public const int IntraLength = 8;
    public const int CompOffset = 446;
    public const int CompLength = 10;
    public const int CompDirOffset = 456;
    public const int CompDirLength = 10;
    public const int JntCompOffset = 466;
    public const int JntCompLength = 12;
    public const int MaskCompOffset = 478;
    public const int MaskCompLength = 12;
    public const int WedgeCompOffset = 490;
    public const int WedgeCompLength = 18;
    public const int RefOffset = 508;
    public const int RefLength = 36;
    public const int CompFwdRefOffset = 544;
    public const int CompFwdRefLength = 18;
    public const int CompBwdRefOffset = 562;
    public const int CompBwdRefLength = 12;
    public const int CompUniRefOffset = 574;
    public const int CompUniRefLength = 18;
    public const int SkipModeOffset = 592;
    public const int SkipModeLength = 6;
    public const int SegPredOffset = 598;
    public const int SegPredLength = 6;
    public const int ObmcOffset = 604;
    public const int ObmcLength = 44;
    public const int InterTotalLength = 648;

    public static ReadOnlySpan<ushort> Inter =>
    [
        30330, 28328, 26169, 24105, 21763, 19894, 17017, 14674, 12409, 10406, 8641, 7066, 5016, 3318, 1597, 0,
        31962, 29502, 26763, 26030, 25550, 25401, 24997, 18180, 16445, 15401, 14316, 13346, 9929, 6641, 3139, 0,
        29989, 29030, 28085, 25555, 24993, 24751, 24113, 18411, 14829, 11436, 8248, 5298, 3312, 2239, 1112, 0,
        31084, 29143, 27093, 25660, 23466, 21494, 18339, 15624, 13605, 11807, 9884, 8297, 6049, 4054, 1891, 0,
        31626, 29277, 26491, 25454, 24679, 24413, 23745, 19144, 17399, 16038, 14654, 13455, 10247, 6756, 3218, 0,
        30026, 28573, 27041, 24733, 23788, 23432, 22622, 18644, 15498, 12235, 9334, 6796, 4824, 3198, 1352, 0,
        31041, 28820, 26667, 24972, 22927, 20424, 17002, 13824, 12130, 10730, 8805, 7457, 5780, 4002, 1756, 0,
        32614, 31781, 30843, 30717, 30680, 30657, 30617, 9735, 9065, 8484, 7783, 7084, 5509, 3885, 1857, 0,
        31633, 31446, 31275, 30133, 30072, 30031, 29998, 11752, 9833, 7711, 5517, 3595, 2679, 1808, 835, 0,
        25008, 18945, 16960, 15127, 13612, 12102, 5877, 0, 22038, 13316, 11623, 10019, 8729, 7637, 4044, 0,
        22104, 12547, 11180, 9862, 8473, 7381, 4332, 0, 19470, 15784, 12297, 8586, 7701, 7032, 6346, 0,
        13864, 9443, 7526, 5336, 4870, 4510, 2010, 0, 22043, 15314, 12644, 9948, 8573, 7600, 6722, 0,
        15643, 8495, 6954, 5276, 4554, 4064, 2176, 0, 19722, 9554, 8263, 6826, 5333, 4326, 3438, 0,
        833, 48, 0, 0, 27200, 49, 0, 0, 32346, 29830, 0, 0, 4524, 160, 0, 0,
        1562, 815, 0, 0, 27906, 647, 0, 0, 31998, 31616, 0, 0, 11879, 7131, 0, 0,
        858, 44, 0, 0, 28648, 56, 0, 0, 32463, 30521, 0, 0, 5365, 132, 0, 0,
        1746, 759, 0, 0, 29805, 675, 0, 0, 32167, 31825, 0, 0, 17799, 11370, 0, 0,
        261, 210, 0, 0, 1890, 1433, 0, 0, 3870, 2371, 0, 0, 3252, 2067, 0, 0,
        11089, 5938, 0, 0, 3026, 1565, 0, 0, 12408, 4706, 0, 0, 6508, 3652, 0, 0,
        21162, 8460, 0, 0, 6337, 1994, 0, 0, 3795, 1174, 0, 0, 27645, 9162, 0, 0,
        13349, 5958, 0, 0, 27377, 7240, 0, 0, 0, 0, 0, 0, 3969, 1378, 0, 0,
        28030, 8003, 0, 0, 25117, 8008, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 24576, 16384, 8192, 0, 30893, 21686, 5436, 0,
        30295, 22772, 6380, 0, 28530, 21231, 6842, 0, 16384, 0, 5881, 0, 5171, 0, 2531, 0,
        0, 0, 0, 0, 0, 0, 12732, 0, 7811, 0, 6064, 0, 5238, 0, 3204, 0,
        3324, 0, 5896, 0, 8733, 0, 16138, 0, 17429, 0, 24382, 0, 20546, 0, 28092, 0,
        30593, 0, 31714, 0, 8794, 0, 8580, 0, 14920, 0, 4146, 0, 8456, 0, 12845, 0,
        19664, 0, 8208, 0, 13823, 0, 31962, 0, 16106, 0, 12582, 0, 6230, 0, 5940, 0,
        8733, 0, 20737, 0, 22128, 0, 29867, 0, 31570, 0, 30698, 0, 23602, 0, 25269, 0,
        10293, 0, 14524, 0, 19903, 0, 25715, 0, 19509, 0, 23434, 0, 28124, 0, 6161, 0,
        9877, 0, 13928, 0, 8174, 0, 12834, 0, 10094, 0, 9337, 0, 19597, 0, 21298, 0,
        22998, 0, 23668, 0, 24535, 0, 26596, 0, 20948, 0, 25067, 0, 27871, 0, 15795, 0,
        3024, 0, 31213, 0, 16017, 0, 2489, 0, 28532, 0, 13121, 0, 1574, 0, 24118, 0,
        7995, 0, 873, 0, 31864, 0, 21754, 0, 5893, 0, 31324, 0, 17681, 0, 2464, 0,
        27822, 0, 12877, 0, 2037, 0, 23300, 0, 10327, 0, 1709, 0, 31265, 0, 17608, 0,
        5224, 0, 30533, 0, 15586, 0, 2162, 0, 31345, 0, 17593, 0, 2279, 0, 27484, 0,
        9616, 0, 994, 0, 28903, 0, 18595, 0, 7648, 0, 29640, 0, 17498, 0, 6058, 0,
        147, 0, 12060, 0, 24641, 0, 16384, 0, 16384, 0, 16384, 0, 130, 0, 1208, 0,
        1754, 0, 2640, 0, 10685, 0, 5889, 0, 9945, 0, 6951, 0, 17626, 0, 11867, 0,
        8760, 0, 18345, 0, 15336, 0, 23467, 0, 0, 0, 9104, 0, 23397, 0, 22331, 0,
        0, 0, 0, 0, 0, 0, 0, 0
    ];
}
