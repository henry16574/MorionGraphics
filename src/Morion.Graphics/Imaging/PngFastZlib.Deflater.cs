using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Imaging;

internal static partial class PngFastZlib
{
    private const int Hash4Bits = 15;
    private const int Hash4Size = 1 << Hash4Bits;       // 32,768 entries (128 KB)
    private const int Hash4Shift = 32 - Hash4Bits;      // 17

    private const int Hash3Bits = 15;
    private const int Hash3Size = 1 << Hash3Bits;       // 32,768 entries (128 KB)
    private const int Hash3Shift = 32 - Hash3Bits;      // 17

    private const int WindowSize = 32_768;
    private const int WindowMask = WindowSize - 1;
    private const int MaxSearchDist = WindowSize - 1;   // 32,767 guarantees prev4[cand & WindowMask] is never overwritten by curAbs
    private const int MaxMatchLen = 258;
    private const int MaxBlockTokens = 65_536;          // 256 KB token buffer (fewer Huffman headers, ~1-2 blocks per 256 KB chunk)
    private const int InitialBaseOffset = WindowSize + 1;

    [ThreadStatic]
    private static DeflateScratch? t_deflateScratch;

    private sealed class DeflateScratch
    {
        public readonly int[] Head4 = new int[Hash4Size];
        public readonly int[] Prev4 = new int[WindowSize];
        public readonly int[] Head3 = new int[Hash3Size];
        public readonly uint[] Tokens = new uint[MaxBlockTokens + 32];
        public int BaseOffset = InitialBaseOffset;

        public void EnsureSafeBaseOffset(int neededSpan)
        {
            if ((long)BaseOffset + neededSpan + WindowSize + 16 <= int.MaxValue)
                return;
            Array.Clear(Head4);
            Array.Clear(Prev4);
            Array.Clear(Head3);
            BaseOffset = InitialBaseOffset;
        }

        public void AdvanceEpoch(int consumedBytes)
        {
            long next = (long)BaseOffset + consumedBytes + WindowSize + 1;
            if (next + WindowSize + 16 > int.MaxValue)
            {
                Array.Clear(Head4);
                Array.Clear(Prev4);
                Array.Clear(Head3);
                BaseOffset = InitialBaseOffset;
            }
            else
            {
                BaseOffset = (int)next;
            }
        }
    }

    private readonly struct DeflateProfile(
        int maxChain,
        int goodLen,
        int niceLen,
        int maxLazyLen,
        int maxInsertLen,
        int maxLen3Dist,
        bool enableHash3,
        int missShift)
    {
        public readonly int MaxChain = maxChain;
        public readonly int GoodLen = goodLen;
        public readonly int NiceLen = niceLen;
        public readonly int MaxLazyLen = maxLazyLen;
        public readonly int MaxInsertLen = maxInsertLen;
        public readonly int MaxLen3Dist = maxLen3Dist;
        public readonly bool EnableHash3 = enableHash3;
        public readonly int MissShift = missShift;

        public static DeflateProfile FromLevel(CompressionLevel level) => level switch
        {
            CompressionLevel.Fastest => new DeflateProfile(
                maxChain: 4, goodLen: 8, niceLen: 16, maxLazyLen: 0,
                maxInsertLen: 8, maxLen3Dist: 4096, enableHash3: false, missShift: 5),
            _ => new DeflateProfile(
                maxChain: 18, goodLen: 10, niceLen: 40, maxLazyLen: 20,
                maxInsertLen: 32, maxLen3Dist: 4096, enableHash3: true, missShift: 0)
        };
    }

    /// <summary>
    /// 純託管高速 RFC 1950 + 1951 ZLib 壓縮（直接寫入 <see cref="PooledBufferWriter"/>）：
    /// 內建 L2 常駐雙層雜湊鏈、64-bit XOR/TZCNT 匹配延伸、延遲匹配、自動 Dynamic/Fixed/Stored 區塊挑選與 AVX2 Adler-32。
    /// </summary>
    internal static void CompressZlib(
        ReadOnlySpan<byte> input,
        CompressionLevel level,
        PooledBufferWriter output)
    {
        byte cmf = 0x78;
        byte flg = level switch
        {
            CompressionLevel.NoCompression or CompressionLevel.Fastest => 0x01,
            CompressionLevel.SmallestSize => 0xDA,
            _ => 0x9C
        };

        Span<byte> hdr = output.GetSpan(2);
        hdr[0] = cmf;
        hdr[1] = flg;
        output.Advance(2);

        if (level == CompressionLevel.NoCompression)
        {
            DeflateBitState storedBits = default;
            int maxStored = input.Length + (Math.Max(1, (input.Length + 65534) / 65535) * 5) + 16;
            Span<byte> dst = output.GetSpan(maxStored);
            ref byte dstRef = ref MemoryMarshal.GetReference(dst);
            int dstPos = 0;
            EmitStoredChunks(input, isFinal: true, ref storedBits, ref dstRef, ref dstPos);
            output.Advance(dstPos);
        }
        else
        {
            CompressDeflateRaw(input, level, output, emitSyncFlush: false);
        }

        uint adler = ComputeAdler32(input);
        Span<byte> trailer = output.GetSpan(4);
        BinaryPrimitives.WriteUInt32BigEndian(trailer, adler);
        output.Advance(4);
    }

    /// <summary>
    /// 純託管高速 RFC 1951 原始 DEFLATE 壓縮（可選擇結尾輸出 <c>Z_SYNC_FLUSH</c> 供多條帶平行串接）。
    /// </summary>
    internal static void CompressDeflateRaw(
        ReadOnlySpan<byte> input,
        CompressionLevel level,
        PooledBufferWriter output,
        bool emitSyncFlush)
    {
        DeflateBitState bits = default;
        if (input.IsEmpty)
        {
            if (emitSyncFlush)
                EmitSyncFlushMarker(ref bits, output);
            else
                EmitEmptyFinalFixedBlock(ref bits, output);
            return;
        }

        if (level == CompressionLevel.NoCompression)
        {
            int maxStored = input.Length + (Math.Max(1, (input.Length + 65534) / 65535) * 5) + 16;
            Span<byte> dst = output.GetSpan(maxStored);
            ref byte dstRef = ref MemoryMarshal.GetReference(dst);
            int dstPos = 0;
            EmitStoredChunks(input, isFinal: !emitSyncFlush, ref bits, ref dstRef, ref dstPos);
            output.Advance(dstPos);
            if (emitSyncFlush)
                EmitSyncFlushMarker(ref bits, output);
            return;
        }

        DeflateScratch scratch = t_deflateScratch ??= new DeflateScratch();
        scratch.EnsureSafeBaseOffset(input.Length);
        DeflateProfile profile = DeflateProfile.FromLevel(level);

        CompressSpanCore(
            input,
            startOffset: 0,
            logicalOrigin: 0,
            isFinalChunk: !emitSyncFlush,
            profile,
            scratch,
            ref bits,
            output);

        if (emitSyncFlush)
            EmitSyncFlushMarker(ref bits, output);

        scratch.AdvanceEpoch(input.Length);
    }

    /// <summary>
    /// 串流式滑動視窗 ZLib / 原始 DEFLATE 壓縮會話（256 KB 塊 + 32 KB 跨塊滑動視窗），
    /// 免除大圖 10+ MB 全幀 scanline 配置並於 L2 熱區同步計算 Adler-32；支援 <c>Z_SYNC_FLUSH</c> 供平行條帶串接。
    /// </summary>
    internal ref struct StreamingZlibDeflater
    {
        private readonly PooledBufferWriter _output;
        private readonly DeflateScratch _scratch;
        private readonly DeflateProfile _profile;
        private readonly CompressionLevel _level;
        private readonly bool _wrapZlib;
        private readonly bool _emitSyncFlush;
        private readonly byte[] _windowBuf;
        private readonly int _chunkCapacity;
        private DeflateBitState _bits;
        private int _histLen;
        private int _bufferedLen;
        private int _streamOrigin;
        private int _totalConsumed;
        private uint _adler;
        private bool _finished;
        private bool _disposed;

        public uint CurrentAdler32 => _adler;

        public StreamingZlibDeflater(
            PooledBufferWriter output,
            CompressionLevel level,
            bool wrapZlib = true,
            bool emitSyncFlush = false,
            int chunkCapacity = 262_144)
        {
            _output = output;
            _level = level;
            _wrapZlib = wrapZlib;
            _emitSyncFlush = !wrapZlib && emitSyncFlush;
            _profile = DeflateProfile.FromLevel(level);
            _scratch = t_deflateScratch ??= new DeflateScratch();
            _chunkCapacity = Math.Max(WindowSize, chunkCapacity);
            _windowBuf = ArrayPool<byte>.Shared.Rent(WindowSize + _chunkCapacity);
            _bits = default;
            _histLen = 0;
            _bufferedLen = 0;
            _streamOrigin = 0;
            _totalConsumed = 0;
            _adler = 1u;
            _finished = false;
            _disposed = false;

            if (_wrapZlib)
            {
                byte cmf = 0x78;
                byte flg = level switch
                {
                    CompressionLevel.NoCompression or CompressionLevel.Fastest => 0x01,
                    CompressionLevel.SmallestSize => 0xDA,
                    _ => 0x9C
                };
                Span<byte> hdr = output.GetSpan(2);
                hdr[0] = cmf;
                hdr[1] = flg;
                output.Advance(2);
            }
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty) return;
            _adler = UpdateAdler32(_adler, data);

            int offset = 0;
            while (offset < data.Length)
            {
                int space = _chunkCapacity - _bufferedLen;
                int take = Math.Min(space, data.Length - offset);
                data.Slice(offset, take).CopyTo(_windowBuf.AsSpan(_histLen + _bufferedLen, take));
                _bufferedLen += take;
                offset += take;

                if (_bufferedLen == _chunkCapacity)
                    FlushChunk(isFinal: false);
            }
        }

        public void Finish()
        {
            if (_finished) return;
            _finished = true;

            if (_bufferedLen > 0)
            {
                FlushChunk(isFinal: !_emitSyncFlush);
            }
            else if (!_emitSyncFlush)
            {
                EmitEmptyFinalFixedBlock(ref _bits, _output);
            }

            if (_emitSyncFlush)
                EmitSyncFlushMarker(ref _bits, _output);

            if (_wrapZlib)
            {
                Span<byte> trailer = _output.GetSpan(4);
                BinaryPrimitives.WriteUInt32BigEndian(trailer, _adler);
                _output.Advance(4);
            }

            _scratch.AdvanceEpoch(_totalConsumed);
        }

        private void FlushChunk(bool isFinal)
        {
            int len = _bufferedLen;
            int totalSlice = _histLen + len;
            _scratch.EnsureSafeBaseOffset(_streamOrigin + totalSlice);

            if (_level == CompressionLevel.NoCompression)
            {
                int maxStored = len + (Math.Max(1, (len + 65534) / 65535) * 5) + 16;
                Span<byte> dst = _output.GetSpan(maxStored);
                ref byte dstRef = ref MemoryMarshal.GetReference(dst);
                int dstPos = 0;
                EmitStoredChunks(_windowBuf.AsSpan(_histLen, len), isFinal, ref _bits, ref dstRef, ref dstPos);
                _output.Advance(dstPos);
            }
            else
            {
                CompressSpanCore(
                    _windowBuf.AsSpan(0, totalSlice),
                    startOffset: _histLen,
                    logicalOrigin: _streamOrigin,
                    isFinalChunk: isFinal,
                    _profile,
                    _scratch,
                    ref _bits,
                    _output);
            }

            _totalConsumed += len;
            if (!isFinal)
            {
                int newHist = Math.Min(WindowSize, totalSlice);
                Buffer.BlockCopy(_windowBuf, totalSlice - newHist, _windowBuf, 0, newHist);
                _histLen = newHist;
                _streamOrigin = _totalConsumed - newHist;
            }
            _bufferedLen = 0;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                ArrayPool<byte>.Shared.Return(_windowBuf);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Mask3(uint v4) => BitConverter.IsLittleEndian ? (v4 & 0x00FF_FFFFu) : (v4 & 0xFFFF_FF00u);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeHash4(uint v4) => (int)((v4 * 0x1E35A7BDu) >> Hash4Shift);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeHash3(uint v4) => (int)((Mask3(v4) * 0x1E35A7BDu) >> Hash3Shift);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InsertHash4Only(ref int head4Ref, ref int prev4Ref, uint v4, int absPos)
    {
        int h4 = ComputeHash4(v4);
        ref int hSlot = ref Unsafe.Add(ref head4Ref, h4);
        Unsafe.Add(ref prev4Ref, absPos & WindowMask) = hSlot;
        hSlot = absPos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ExtendMatch(ref byte srcRef, int pos, int candPos, int maxLen, int initialLen)
    {
        int len = initialLen;
        if (BitConverter.IsLittleEndian)
        {
            while (len + 8 <= maxLen)
            {
                ulong diff = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcRef, pos + len))
                           ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcRef, candPos + len));
                if (diff != 0)
                    return len + (BitOperations.TrailingZeroCount(diff) >> 3);
                len += 8;
            }
        }
        else
        {
            while (len + 8 <= maxLen)
            {
                ulong diff = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcRef, pos + len))
                           ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcRef, candPos + len));
                if (diff != 0)
                    return len + (BitOperations.LeadingZeroCount(diff) >> 3);
                len += 8;
            }
        }

        while (len < maxLen && Unsafe.Add(ref srcRef, pos + len) == Unsafe.Add(ref srcRef, candPos + len))
            len++;
        return len;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindBestMatch(
        ref byte srcRef,
        ref int head4Ref,
        ref int prev4Ref,
        ref int head3Ref,
        int pos,
        int curAbs,
        int maxLen,
        uint cur4,
        int maxChain,
        int goodLen,
        int niceLen,
        int maxLen3Dist,
        bool enableHash3,
        out int bestDist)
    {
        int bestLen = 0;
        bestDist = 0;
        int checkedCand = 0;
        int nice = Math.Min(niceLen, maxLen);

        // 1. Probe 3-byte direct hash first (catches RGB24 3-byte pixel repeats & seeds bestLen).
        if (enableHash3)
        {
            int h3 = ComputeHash3(cur4);
            ref int h3Slot = ref Unsafe.Add(ref head3Ref, h3);
            int c3 = h3Slot;
            h3Slot = curAbs;

            uint d3 = (uint)(curAbs - c3);
            if (d3 - 1u < (uint)maxLen3Dist)
            {
                int p3 = pos - (int)d3;
                uint v3 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, p3));
                if (Mask3(v3) == Mask3(cur4))
                {
                    bestDist = (int)d3;
                    if (v3 == cur4)
                    {
                        checkedCand = c3;
                        bestLen = ExtendMatch(ref srcRef, pos, p3, maxLen, 4);
                        if (bestLen >= nice)
                        {
                            InsertHash4Only(ref head4Ref, ref prev4Ref, cur4, curAbs);
                            return bestLen;
                        }
                    }
                    else
                    {
                        bestLen = 3;
                    }
                }
            }
        }

        // 2. Insert current position into 4-byte hash chain and walk up to maxChain candidates.
        int h4 = ComputeHash4(cur4);
        ref int h4Slot = ref Unsafe.Add(ref head4Ref, h4);
        int cand = h4Slot;
        Unsafe.Add(ref prev4Ref, curAbs & WindowMask) = cand;
        h4Slot = curAbs;

        if (cand == checkedCand && checkedCand != 0)
            cand = Unsafe.Add(ref prev4Ref, cand & WindowMask);

        int limit = maxChain;
        if (bestLen >= goodLen)
            limit >>= 2;

        if (bestLen < 4)
        {
            while (limit > 0)
            {
                uint dist = (uint)(curAbs - cand);
                if (dist - 1u >= MaxSearchDist)
                    return bestLen;

                int p = pos - (int)dist;
                if (Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, p)) == cur4)
                {
                    bestLen = ExtendMatch(ref srcRef, pos, p, maxLen, 4);
                    bestDist = (int)dist;
                    if (bestLen >= nice)
                        return bestLen;
                    if (bestLen >= goodLen)
                        limit >>= 1;
                    cand = Unsafe.Add(ref prev4Ref, cand & WindowMask);
                    limit--;
                    break;
                }

                cand = Unsafe.Add(ref prev4Ref, cand & WindowMask);
                limit--;
            }
        }

        if (bestLen >= 4 && limit > 0)
        {
            uint end4 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, pos + bestLen - 3));
            while (limit-- > 0)
            {
                uint dist = (uint)(curAbs - cand);
                if (dist - 1u >= MaxSearchDist)
                    break;

                int p = pos - (int)dist;
                if (Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, p + bestLen - 3)) == end4 &&
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, p)) == cur4)
                {
                    int len = ExtendMatch(ref srcRef, pos, p, maxLen, 4);
                    if (len > bestLen)
                    {
                        bestLen = len;
                        bestDist = (int)dist;
                        if (bestLen >= nice)
                            break;
                        end4 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, pos + bestLen - 3));
                    }
                }

                cand = Unsafe.Add(ref prev4Ref, cand & WindowMask);
            }
        }

        return bestLen;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void CompressSpanCore(
        ReadOnlySpan<byte> window,
        int startOffset,
        int logicalOrigin,
        bool isFinalChunk,
        DeflateProfile profile,
        DeflateScratch scratch,
        ref DeflateBitState bits,
        PooledBufferWriter output)
    {
        ref byte srcRef = ref MemoryMarshal.GetReference(window);
        ref int head4Ref = ref MemoryMarshal.GetArrayDataReference(scratch.Head4);
        ref int prev4Ref = ref MemoryMarshal.GetArrayDataReference(scratch.Prev4);
        ref int head3Ref = ref MemoryMarshal.GetArrayDataReference(scratch.Head3);
        ref uint tokRef = ref MemoryMarshal.GetArrayDataReference(scratch.Tokens);
        ref ushort lenToSymRef = ref MemoryMarshal.GetArrayDataReference(LenToSym);

        Span<uint> litFreqs = stackalloc uint[NumLitLenSyms];
        Span<uint> distFreqs = stackalloc uint[NumDistSyms];
        litFreqs.Clear();
        distFreqs.Clear();

        int end = window.Length;
        int matchLimit = end - 4;
        int baseAbs = scratch.BaseOffset + logicalOrigin;
        int pos = startOffset;
        int blockStart = startOffset;
        int tokCount = 0;

        int maxChain = profile.MaxChain;
        int goodLen = profile.GoodLen;
        int niceLen = profile.NiceLen;
        int maxLazyLen = profile.MaxLazyLen;
        int maxInsertLen = profile.MaxInsertLen;
        int maxLen3Dist = profile.MaxLen3Dist;
        bool enableHash3 = profile.EnableHash3;
        int missShift = profile.MissShift;
        int misses = 0;

        while (pos <= matchLimit)
        {
            int curAbs = baseAbs + pos;
            uint cur4 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, pos));
            int maxLen = Math.Min(MaxMatchLen, end - pos);

            int bestLen = FindBestMatch(
                ref srcRef, ref head4Ref, ref prev4Ref, ref head3Ref,
                pos, curAbs, maxLen, cur4, maxChain, goodLen, niceLen, maxLen3Dist, enableHash3, out int bestDist);

            if (bestLen < 3)
            {
                int step = missShift > 0 ? Math.Min(16, 1 + (misses >> missShift)) : 1;
                int maxStep = Math.Min(matchLimit + 1 - pos, MaxBlockTokens - tokCount);
                if (step > maxStep) step = Math.Max(1, maxStep);
                for (int k = 0; k < step; k++)
                {
                    byte lit = Unsafe.Add(ref srcRef, pos++);
                    Unsafe.Add(ref tokRef, tokCount++) = lit;
                    litFreqs[lit]++;
                }
                misses++;
                if (tokCount >= MaxBlockTokens)
                {
                    litFreqs[256]++;
                    EmitOptimalBlock(
                        scratch.Tokens.AsSpan(0, tokCount),
                        window.Slice(blockStart, pos - blockStart),
                        litFreqs, distFreqs,
                        isFinal: isFinalChunk && pos >= end,
                        ref bits, output);
                    blockStart = pos;
                    tokCount = 0;
                    litFreqs.Clear();
                    distFreqs.Clear();
                }
                continue;
            }

            misses = 0;

            // Zlib-style chained lazy evaluation while match is short (< maxLazyLen).
            bool nextHashed = false;
            while (bestLen < maxLazyLen && pos + 1 <= matchLimit)
            {
                int nextPos = pos + 1;
                int nextAbs = baseAbs + nextPos;
                uint next4 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, nextPos));
                int nextMax = Math.Min(MaxMatchLen, end - nextPos);
                int lazyChain = bestLen >= goodLen ? (maxChain >> 2) : (maxChain >> 1);
                int nextLen = FindBestMatch(
                    ref srcRef, ref head4Ref, ref prev4Ref, ref head3Ref,
                    nextPos, nextAbs, nextMax, next4, Math.Max(2, lazyChain), goodLen, niceLen, maxLen3Dist, enableHash3, out int nextDist);

                if (nextLen > bestLen + 1 || (nextLen == bestLen + 1 && (bestLen < 4 || nextDist < bestDist * 4)) ||
                    (nextLen == bestLen && nextDist < (bestDist >> 3)))
                {
                    byte lit = Unsafe.Add(ref srcRef, pos++);
                    Unsafe.Add(ref tokRef, tokCount++) = lit;
                    litFreqs[lit]++;
                    bestLen = nextLen;
                    bestDist = nextDist;
                    nextHashed = false;

                    if (tokCount >= MaxBlockTokens)
                    {
                        litFreqs[256]++;
                        EmitOptimalBlock(
                            scratch.Tokens.AsSpan(0, tokCount),
                            window.Slice(blockStart, pos - blockStart),
                            litFreqs, distFreqs,
                            isFinal: false,
                            ref bits, output);
                        blockStart = pos;
                        tokCount = 0;
                        litFreqs.Clear();
                        distFreqs.Clear();
                    }
                }
                else
                {
                    nextHashed = true;
                    break;
                }
            }

            // Record match token and update symbol histograms.
            int lenIdx = bestLen - 3;
            int distM1 = bestDist - 1;
            Unsafe.Add(ref tokRef, tokCount++) = 0x8000_0000u | ((uint)lenIdx << 15) | (uint)distM1;
            litFreqs[Unsafe.Add(ref lenToSymRef, lenIdx)]++;
            distFreqs[GetDistSymbol(distM1)]++;

            // Smart interior hashing: hash short/medium matches thoroughly; sample ends of long runs.
            int nextAfterMatch = pos + bestLen;
            int hashEnd = Math.Min(nextAfterMatch, matchLimit + 1);
            int hashStart = pos + (nextHashed ? 2 : 1);
            if (bestLen <= maxInsertLen)
            {
                bool updateH3 = enableHash3 && bestLen <= 16;
                for (int p = hashStart; p < hashEnd; p++)
                {
                    uint v = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, p));
                    int pAbs = baseAbs + p;
                    InsertHash4Only(ref head4Ref, ref prev4Ref, v, pAbs);
                    if (updateH3)
                        Unsafe.Add(ref head3Ref, ComputeHash3(v)) = pAbs;
                }
            }
            else if (hashStart < hashEnd)
            {
                uint vFirst = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, hashStart));
                InsertHash4Only(ref head4Ref, ref prev4Ref, vFirst, baseAbs + hashStart);
                int lastP = hashEnd - 1;
                if (lastP > hashStart)
                {
                    uint vLast = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, lastP));
                    InsertHash4Only(ref head4Ref, ref prev4Ref, vLast, baseAbs + lastP);
                }
            }

            pos = nextAfterMatch;

            if (tokCount >= MaxBlockTokens)
            {
                litFreqs[256]++;
                EmitOptimalBlock(
                    scratch.Tokens.AsSpan(0, tokCount),
                    window.Slice(blockStart, pos - blockStart),
                    litFreqs, distFreqs,
                    isFinal: isFinalChunk && pos >= end,
                    ref bits, output);
                blockStart = pos;
                tokCount = 0;
                litFreqs.Clear();
                distFreqs.Clear();
            }
        }

        // Emit remaining tail bytes (< 4 bytes left).
        while (pos < end)
        {
            byte lit = Unsafe.Add(ref srcRef, pos++);
            Unsafe.Add(ref tokRef, tokCount++) = lit;
            litFreqs[lit]++;
        }

        if (tokCount > 0 || (isFinalChunk && blockStart == startOffset))
        {
            litFreqs[256]++;
            EmitOptimalBlock(
                scratch.Tokens.AsSpan(0, tokCount),
                window.Slice(blockStart, pos - blockStart),
                litFreqs, distFreqs,
                isFinal: isFinalChunk,
                ref bits, output);
        }
    }
}
