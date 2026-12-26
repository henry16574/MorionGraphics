namespace Morion.Graphics.Imaging;

public static partial class JpegDecoder
{
    [ThreadStatic]
    private static JpegScratch? t_scratch;

    private sealed class JpegScratch
    {
        public readonly int[][] QTables = new int[4][];
        public readonly int[][] QPool = [new int[64], new int[64], new int[64], new int[64]];
        public readonly HuffmanTable?[] DcTables = new HuffmanTable?[4];
        public readonly HuffmanTable?[] AcTables = new HuffmanTable?[4];
        public readonly HuffmanTable[] DcPool =
        [
            new() { Values = new byte[256] },
            new() { Values = new byte[256] },
            new() { Values = new byte[256] },
            new() { Values = new byte[256] }
        ];
        public readonly HuffmanTable[] AcPool =
        [
            new() { Values = new byte[256], FastAcLut = new int[HuffmanTable.FastSize] },
            new() { Values = new byte[256], FastAcLut = new int[HuffmanTable.FastSize] },
            new() { Values = new byte[256], FastAcLut = new int[HuffmanTable.FastSize] },
            new() { Values = new byte[256], FastAcLut = new int[HuffmanTable.FastSize] }
        ];
        public readonly ComponentInfo[] CompPool = [new(), new(), new(), new()];
        public readonly ComponentInfo[][] CompArr = [[], new ComponentInfo[1], new ComponentInfo[2], new ComponentInfo[3], new ComponentInfo[4]];
        public readonly ComponentInfo[][] ScanArr = [[], new ComponentInfo[1], new ComponentInfo[2], new ComponentInfo[3], new ComponentInfo[4]];
        public readonly int[][][] QtArr = [[], new int[1][], new int[2][], new int[3][], new int[4][]];
        public readonly HuffmanTable[][] DcArr = [[], new HuffmanTable[1], new HuffmanTable[2], new HuffmanTable[3], new HuffmanTable[4]];
        public readonly HuffmanTable[][] AcArr = [[], new HuffmanTable[1], new HuffmanTable[2], new HuffmanTable[3], new HuffmanTable[4]];

        public void Reset()
        {
            Array.Clear(QTables);
            Array.Clear(DcTables);
            Array.Clear(AcTables);
        }
    }
}
