using Morion.Graphics.Hardware.Interop;

namespace Morion.Graphics.Hardware.Video;

internal sealed unsafe partial class Av1DxvaBitstreamParser
{
    private bool ParseTileInfo(ref BitReader br, int frameW, int frameH, ref DXVA_PicParams_AV1_Tiles tiles, out int cols, out int rows, out int szBytes)
    {
        int sbShift = _seq.Use128x128Sb ? 5 : 4;
        int sbCols = (((frameW + 7) >> 3 << 1) + (1 << sbShift) - 1) >> sbShift;
        int sbRows = (((frameH + 7) >> 3 << 1) + (1 << sbShift) - 1) >> sbShift;
        int maxW = 4096 >> (sbShift + 2);
        int maxA = (4096 * 2304) >> (2 * (sbShift + 2));
        int minLC = TileLog2(maxW, sbCols), maxLC = TileLog2(1, Math.Min(sbCols, 64)), maxLR = TileLog2(1, Math.Min(sbRows, 64));
        int minLT = Math.Max(minLC, TileLog2(maxA, sbCols * sbRows));
        int cLog, rLog;
        cols = 0; rows = 0; szBytes = 1;
        if (br.ReadBit() != 0)
        {
            cLog = minLC; while (cLog < maxLC && br.ReadBit() != 0) cLog++;
            int tw = 1 + ((sbCols - 1) >> cLog); cols = 0;
            for (int x = 0; x < sbCols; x += tw)
            {
                if (cols >= 64) return false;
                tiles.Widths[cols++] = (ushort)Math.Min(tw, sbCols - x);
            }
            rLog = Math.Max(minLT - cLog, 0); while (rLog < maxLR && br.ReadBit() != 0) rLog++;
            int th = 1 + ((sbRows - 1) >> rLog); rows = 0;
            for (int y = 0; y < sbRows; y += th)
            {
                if (rows >= 64) return false;
                tiles.Heights[rows++] = (ushort)Math.Min(th, sbRows - y);
            }
        }
        else
        {
            int widest = 0, x = 0; cols = 0;
            while (x < sbCols)
            {
                if (cols >= 64) return false;
                int lim = Math.Min(sbCols - x, maxW);
                int w = lim > 1 ? 1 + (int)br.ReadNs(lim) : 1;
                tiles.Widths[cols++] = (ushort)w; widest = Math.Max(widest, w); x += w;
            }
            cLog = TileLog2(1, cols);
            int area = minLT > 0 ? (sbCols * sbRows) >> (minLT + 1) : sbCols * sbRows;
            int maxH = Math.Max(area / Math.Max(1, widest), 1), y = 0; rows = 0;
            while (y < sbRows)
            {
                if (rows >= 64) return false;
                int lim = Math.Min(sbRows - y, maxH);
                int h = lim > 1 ? 1 + (int)br.ReadNs(lim) : 1;
                tiles.Heights[rows++] = (ushort)h; y += h;
            }
            rLog = TileLog2(1, rows);
        }
        tiles.Cols = (byte)cols; tiles.Rows = (byte)rows; szBytes = 1;
        if (cLog > 0 || rLog > 0) { tiles.ContextUpdateId = (ushort)br.ReadBits(cLog + rLog); szBytes = (int)br.ReadBits(2) + 1; }
        return true;
    }

    private void ResolveShortRefs(ref BitReader br, int orderHint, scoped Span<int> refIdx)
    {
        refIdx.Fill(-1); refIdx[0] = (int)br.ReadBits(3); refIdx[3] = (int)br.ReadBits(3);
        Span<int> sh = stackalloc int[8]; Span<bool> used = stackalloc bool[8];
        int cur = 1 << (_seq.OrderHintBits - 1);
        for (int i = 0; i < 8; i++) sh[i] = cur + RelDist(_dpb[i].OrderHint, orderHint);
        used[refIdx[0]] = true; used[refIdx[3]] = true;
        int latest = -1;
        for (int i = 0; i < 8; i++) if (!used[i] && sh[i] >= cur && sh[i] >= latest) { refIdx[6] = i; latest = sh[i]; }
        if (latest != -1) used[refIdx[6]] = true;
        for (int r = 4; r <= 5; r++)
        {
            int ear = int.MaxValue;
            for (int i = 0; i < 8; i++) if (!used[i] && sh[i] >= cur && sh[i] < ear) { refIdx[r] = i; ear = sh[i]; }
            if (ear != int.MaxValue) used[refIdx[r]] = true;
        }
        for (int r = 1; r < 7; r++)
        {
            if (refIdx[r] >= 0) continue; latest = -1;
            for (int j = 0; j < 8; j++) if (!used[j] && sh[j] < cur && sh[j] >= latest) { refIdx[r] = j; latest = sh[j]; }
            if (latest != -1) used[refIdx[r]] = true;
        }
        int earAll = int.MaxValue, fb = 0;
        for (int i = 0; i < 8; i++) if (sh[i] < earAll) { fb = i; earAll = sh[i]; }
        for (int i = 0; i < 7; i++) if (refIdx[i] < 0) refIdx[i] = fb;
    }

    private bool CanUseSkipMode(int curPoc, Span<int> refIdx)
    {
        int ob = -1, oa = -1;
        for (int i = 0; i < 7; i++)
        {
            int rPoc = _dpb[refIdx[i]].OrderHint;
            int d = RelDist(rPoc, curPoc);
            if (d > 0 && (oa == -1 || RelDist(oa, rPoc) > 0)) oa = rPoc;
            else if (d < 0 && (ob == -1 || RelDist(rPoc, ob) > 0)) ob = rPoc;
        }
        if (ob != -1 && oa != -1) return true;
        if (ob != -1)
            for (int i = 0; i < 7; i++)
                if (RelDist(_dpb[refIdx[i]].OrderHint, ob) < 0) return true;
        return false;
    }

    private int RelDist(int a, int b)
    {
        int d = a - b;
        int m = 1 << (_seq.OrderHintBits - 1);
        return (d & (m - 1)) - (d & m);
    }

    private static bool SkipAndFillFilmGrain(ref BitReader br, ref DXVA_PicParams_AV1_FilmGrain fg, bool mono, bool isIdentity, int frameType, DpbSlot[] dpb)
    {
        if (br.ReadBit() == 0) return true;
        ushort seed = (ushort)br.ReadBits(16);
        fg.GrainSeed = seed;
        bool updateGrain = (frameType != InterFrame && frameType != SwitchFrame) || br.ReadBit() != 0;
        if (!updateGrain)
        {
            int refIdx = (int)br.ReadBits(3);
            if ((uint)refIdx < (uint)dpb.Length && dpb[refIdx].Valid)
            {
                fg = dpb[refIdx].FilmGrain;
                fg.GrainSeed = seed;
            }
            return true;
        }
        byte numY = (byte)br.ReadBits(4);
        if (numY > 14) return false;
        fg.NumYPoints = numY;
        for (int i = 0; i < numY; i++) { fg.ScalingPointsY[i * 2] = (byte)br.ReadBits(8); fg.ScalingPointsY[(i * 2) + 1] = (byte)br.ReadBits(8); }
        bool cfl = !mono && br.ReadBit() != 0;
        if (!mono)
        {
            byte numCb = cfl ? (byte)0 : (byte)br.ReadBits(4);
            if (numCb > 10) return false;
            fg.NumCbPoints = numCb;
            for (int i = 0; i < numCb; i++) { fg.ScalingPointsCb[i * 2] = (byte)br.ReadBits(8); fg.ScalingPointsCb[(i * 2) + 1] = (byte)br.ReadBits(8); }
            byte numCr = cfl ? (byte)0 : (byte)br.ReadBits(4);
            if (numCr > 10) return false;
            fg.NumCrPoints = numCr;
            for (int i = 0; i < numCr; i++) { fg.ScalingPointsCr[i * 2] = (byte)br.ReadBits(8); fg.ScalingPointsCr[(i * 2) + 1] = (byte)br.ReadBits(8); }
        }
        int scShift = (int)br.ReadBits(2), arLag = (int)br.ReadBits(2);
        int nY = 2 * arLag * (arLag + 1);
        if (fg.NumYPoints > 0) for (int i = 0; i < nY; i++) fg.ArCoeffsY[i] = (byte)br.ReadBits(8);
        if (cfl || fg.NumCbPoints > 0) for (int i = 0; i < nY + 1; i++) fg.ArCoeffsCb[i] = (byte)br.ReadBits(8);
        if (cfl || fg.NumCrPoints > 0) for (int i = 0; i < nY + 1; i++) fg.ArCoeffsCr[i] = (byte)br.ReadBits(8);
        int arShift = (int)br.ReadBits(2), gsShift = (int)br.ReadBits(2);
        if (fg.NumCbPoints > 0) { fg.CbMult = (byte)br.ReadBits(8); fg.CbLumaMult = (byte)br.ReadBits(8); fg.CbOffset = (short)br.ReadBits(9); }
        if (fg.NumCrPoints > 0) { fg.CrMult = (byte)br.ReadBits(8); fg.CrLumaMult = (byte)br.ReadBits(8); fg.CrOffset = (short)br.ReadBits(9); }
        bool overlap = br.ReadBit() != 0, clipRest = br.ReadBit() != 0;
        fg.ControlFlags = (ushort)(1 | (scShift << 1) | ((cfl ? 1 : 0) << 3) | (arLag << 4) | (arShift << 6) | (gsShift << 8) | ((overlap ? 1 : 0) << 10) | ((clipRest ? 1 : 0) << 11) | ((isIdentity ? 1 : 0) << 12));
        return true;
    }

    private static int ReadSignedSubexp(ref BitReader br, int refVal, int nBits)
    {
        int mx = 1 << nBits, low = -mx, range = (mx * 2) + 1;
        int r = Math.Clamp(refVal, low, mx) - low;
        int v = DecodeSubexp(ref br, range);
        return ((r << 1) <= range ? InvRecenter(r, v) : range - 1 - InvRecenter(range - 1 - r, v)) + low;
    }

    private static int DecodeSubexp(ref BitReader br, int n)
    {
        int i = 0, mk = 0;
        while (true)
        {
            int b2 = i != 0 ? 2 + i : 3, a = 1 << b2;
            if (n <= mk + (3 * a)) return (int)br.ReadNs(n - mk) + mk;
            if (br.ReadBit() != 0) { i++; mk += a; }
            else return (int)br.ReadBits(b2) + mk;
        }
    }

    private static int InvRecenter(int r, int v) => v > 2 * r ? v : ((v & 1) != 0 ? r - ((v + 1) >> 1) : r + (v >> 1));
    private static int FloorLog2(int x) { int r = 0; while (x > 1) { x >>= 1; r++; } return r; }
    private static int TileLog2(int blkSize, int target) { int k = 0; while ((blkSize << k) < target) k++; return k; }

    private ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        public int BitPosition;
        public BitReader(ReadOnlySpan<byte> data) { _data = data; BitPosition = 0; }
        public uint ReadBit()
        {
            int byteIdx = BitPosition >> 3;
            if (byteIdx >= _data.Length) { BitPosition++; return 0; }
            int bit = (_data[byteIdx] >> (7 - (BitPosition & 7))) & 1;
            BitPosition++;
            return (uint)bit;
        }
        public uint ReadBits(int n) { uint v = 0; for (int i = 0; i < n; i++) v = (v << 1) | ReadBit(); return v; }
        public int ReadSu(int n) { uint v = ReadBits(n); uint s = 1u << (n - 1); return (v & s) != 0 ? (int)(v - (s << 1)) : (int)v; }
        public uint ReadUvlc() { int lz = 0; while (lz < 32 && ReadBit() == 0) lz++; return lz >= 32 ? uint.MaxValue : ReadBits(lz) + (1u << lz) - 1u; }
        public uint ReadNs(int n) { if (n <= 1) return 0; int w = FloorLog2(n) + 1, m = (1 << w) - n; uint v = ReadBits(w - 1); return v < m ? v : (v << 1) - (uint)m + ReadBit(); }
    }
}
