namespace Morion.Graphics.Codecs.Av1;

/// <summary>AV1 <c>frame_header_obu()</c> 的 Inter／Switch／ShowExistingFrame 擴充解析輔助方法。</summary>
internal static partial class Av1HeadersParser
{
    private static bool TryParseShortRefSignaling(
        ref Av1BitReader br,
        Av1SequenceHeader seq,
        Av1FrameHeader fh,
        Av1ReferenceSlot?[]? refSlots)
    {
        if (refSlots is null) return false;
        fh.RefFrameIdx[0] = (sbyte)br.ReadBits(3);
        fh.RefFrameIdx[1] = -1;
        fh.RefFrameIdx[2] = -1;
        fh.RefFrameIdx[3] = (sbyte)br.ReadBits(3);
        fh.RefFrameIdx[4] = -1;
        fh.RefFrameIdx[5] = -1;
        fh.RefFrameIdx[6] = -1;

        Span<int> shifted = stackalloc int[8];
        int current = 1 << (seq.OrderHintBits - 1);
        for (int i = 0; i < 8; i++)
        {
            Av1ReferenceSlot? slot = refSlots[i];
            if (slot is null) return false;
            shifted[i] = current + Av1Constants.GetRelativeDist(slot.OrderHint, fh.OrderHint, seq.OrderHintBits);
        }

        Span<bool> used = stackalloc bool[8];
        used[fh.RefFrameIdx[0]] = true;
        used[fh.RefFrameIdx[3]] = true;

        int latest = -1;
        for (int i = 0; i < 8; i++)
        {
            int h = shifted[i];
            if (!used[i] && h >= current && h >= latest)
            {
                fh.RefFrameIdx[6] = (sbyte)i;
                latest = h;
            }
        }
        if (latest != -1) used[fh.RefFrameIdx[6]] = true;

        for (int refIdx = 4; refIdx <= 5; refIdx++)
        {
            int earliest = int.MaxValue;
            for (int i = 0; i < 8; i++)
            {
                int h = shifted[i];
                if (!used[i] && h >= current && h < earliest)
                {
                    fh.RefFrameIdx[refIdx] = (sbyte)i;
                    earliest = h;
                }
            }
            if (earliest != int.MaxValue) used[fh.RefFrameIdx[refIdx]] = true;
        }

        for (int i = 1; i < 7; i++)
        {
            if (fh.RefFrameIdx[i] >= 0) continue;
            latest = -1;
            for (int j = 0; j < 8; j++)
            {
                int h = shifted[j];
                if (!used[j] && h < current && h >= latest)
                {
                    fh.RefFrameIdx[i] = (sbyte)j;
                    latest = h;
                }
            }
            if (latest != -1) used[fh.RefFrameIdx[i]] = true;
        }

        int earliestAll = int.MaxValue;
        int fallbackRef = 0;
        for (int i = 0; i < 8; i++)
        {
            if (shifted[i] < earliestAll)
            {
                fallbackRef = i;
                earliestAll = shifted[i];
            }
        }
        for (int i = 0; i < 7; i++)
        {
            if (fh.RefFrameIdx[i] < 0)
                fh.RefFrameIdx[i] = (sbyte)fallbackRef;
        }
        return true;
    }

    private static bool TryReadFrameSizeWithRefs(
        ref Av1BitReader br,
        Av1SequenceHeader seq,
        Av1FrameHeader fh,
        bool useRef,
        Av1ReferenceSlot?[]? refSlots)
    {
        if (useRef)
        {
            for (int i = 0; i < 7; i++)
            {
                if (br.ReadBit() == 1)
                {
                    int slotIdx = fh.RefFrameIdx[i];
                    Av1ReferenceSlot? r = refSlots is not null && (uint)slotIdx < 8 ? refSlots[slotIdx] : null;
                    if (r is null) return false;
                    fh.UpscaledWidth = r.FrameHeader.UpscaledWidth;
                    fh.FrameHeight = r.FrameHeader.FrameHeight;
                    fh.RenderWidth = r.FrameHeader.RenderWidth;
                    fh.RenderHeight = r.FrameHeader.RenderHeight;
                    ApplySuperres(ref br, seq, fh);
                    return true;
                }
            }
        }

        if (fh.FrameSizeOverride)
        {
            fh.UpscaledWidth = (int)br.ReadBits(seq.WidthBits) + 1;
            fh.FrameHeight = (int)br.ReadBits(seq.HeightBits) + 1;
        }
        else
        {
            fh.UpscaledWidth = seq.Width;
            fh.FrameHeight = seq.Height;
        }
        if (fh.UpscaledWidth <= 0 || fh.FrameHeight <= 0 ||
            (long)fh.UpscaledWidth * fh.FrameHeight > MaxPixelCount)
            return false;

        ApplySuperres(ref br, seq, fh);

        if (br.ReadBit() == 1)
        {
            fh.RenderWidth = (int)br.ReadBits(16) + 1;
            fh.RenderHeight = (int)br.ReadBits(16) + 1;
        }
        else
        {
            fh.RenderWidth = fh.UpscaledWidth;
            fh.RenderHeight = fh.FrameHeight;
        }
        return true;
    }

    private static void ApplySuperres(ref Av1BitReader br, Av1SequenceHeader seq, Av1FrameHeader fh)
    {
        fh.SuperresEnabled = seq.EnableSuperres && br.ReadBit() == 1;
        if (fh.SuperresEnabled)
        {
            fh.SuperresDenom = 9 + (int)br.ReadBits(3);
            fh.FrameWidth = Math.Max(((fh.UpscaledWidth * 8) + (fh.SuperresDenom >> 1)) / fh.SuperresDenom, Math.Min(16, fh.UpscaledWidth));
        }
        else
        {
            fh.SuperresDenom = 8;
            fh.FrameWidth = fh.UpscaledWidth;
        }
    }

    private static bool TryComputeSkipModeRefs(
        Av1SequenceHeader seq,
        Av1FrameHeader fh,
        Av1ReferenceSlot?[]? refSlots)
    {
        fh.SkipModeAllowed = false;
        if (!fh.ReferenceSelect || !fh.IsInterOrSwitch || !seq.EnableOrderHint)
            return true;
        if (refSlots is null)
            return false;

        int curPoc = fh.OrderHint;
        int offBefore = -1, offBeforeIdx = 0;
        int offAfter = -1, offAfterIdx = 0;

        for (int i = 0; i < 7; i++)
        {
            Av1ReferenceSlot? slot = refSlots[fh.RefFrameIdx[i]];
            if (slot is null) return false;
            int refPoc = slot.OrderHint;
            int diff = Av1Constants.GetRelativeDist(refPoc, curPoc, seq.OrderHintBits);
            if (diff > 0)
            {
                if (offAfter == -1 || Av1Constants.GetRelativeDist(offAfter, refPoc, seq.OrderHintBits) > 0)
                {
                    offAfter = refPoc;
                    offAfterIdx = i;
                }
            }
            else if (diff < 0 && (offBefore == -1 || Av1Constants.GetRelativeDist(refPoc, offBefore, seq.OrderHintBits) > 0))
            {
                offBefore = refPoc;
                offBeforeIdx = i;
            }
        }

        if (offBefore != -1 && offAfter != -1)
        {
            fh.SkipModeRefs[0] = (sbyte)Math.Min(offBeforeIdx, offAfterIdx);
            fh.SkipModeRefs[1] = (sbyte)Math.Max(offBeforeIdx, offAfterIdx);
            fh.SkipModeAllowed = true;
        }
        else if (offBefore != -1)
        {
            int offBefore2 = -1, offBefore2Idx = 0;
            for (int i = 0; i < 7; i++)
            {
                Av1ReferenceSlot? slot = refSlots[fh.RefFrameIdx[i]];
                if (slot is null) return false;
                int refPoc = slot.OrderHint;
                if (Av1Constants.GetRelativeDist(refPoc, offBefore, seq.OrderHintBits) < 0)
                {
                    if (offBefore2 == -1 || Av1Constants.GetRelativeDist(refPoc, offBefore2, seq.OrderHintBits) > 0)
                    {
                        offBefore2 = refPoc;
                        offBefore2Idx = i;
                    }
                }
            }
            if (offBefore2 != -1)
            {
                fh.SkipModeRefs[0] = (sbyte)Math.Min(offBeforeIdx, offBefore2Idx);
                fh.SkipModeRefs[1] = (sbyte)Math.Max(offBeforeIdx, offBefore2Idx);
                fh.SkipModeAllowed = true;
            }
        }

        return true;
    }

    private static bool TryParseGlobalMotion(
        ref Av1BitReader br,
        Av1FrameHeader fh,
        Av1ReferenceSlot?[]? refSlots)
    {
        for (int i = 0; i < 7; i++)
            fh.GlobalMotion[i] = Av1WarpMotion.CreateIdentity();

        if (!fh.IsInterOrSwitch) return true;

        for (int i = 0; i < 7; i++)
        {
            Av1WarpType type = br.ReadBit() == 0
                ? Av1WarpType.Identity
                : br.ReadBit() != 0
                    ? Av1WarpType.RotZoom
                    : br.ReadBit() != 0
                        ? Av1WarpType.Translation
                        : Av1WarpType.Affine;

            ref Av1WarpParams gm = ref fh.GlobalMotion[i];
            gm.Type = type;
            if (type == Av1WarpType.Identity) continue;

            Av1WarpParams prev;
            if (fh.PrimaryRefFrame == Av1Constants.PrimaryRefNone)
            {
                prev = Av1WarpMotion.CreateIdentity();
            }
            else
            {
                int slotIdx = fh.RefFrameIdx[fh.PrimaryRefFrame];
                Av1ReferenceSlot? slot = refSlots is not null && (uint)slotIdx < 8 ? refSlots[slotIdx] : null;
                if (slot is null) return false;
                prev = slot.FrameHeader.GlobalMotion[i];
            }

            int bits, shift;
            if (type >= Av1WarpType.RotZoom)
            {
                gm.M2 = (1 << 16) + (2 * ReadSignedSubexp(ref br, (prev.M2 - (1 << 16)) >> 1, 12));
                gm.M3 = 2 * ReadSignedSubexp(ref br, prev.M3 >> 1, 12);
                bits = 12;
                shift = 10;
            }
            else
            {
                bits = fh.AllowHighPrecisionMv ? 9 : 8;
                shift = fh.AllowHighPrecisionMv ? 13 : 14;
            }

            if (type == Av1WarpType.Affine)
            {
                gm.M4 = 2 * ReadSignedSubexp(ref br, prev.M4 >> 1, 12);
                gm.M5 = (1 << 16) + (2 * ReadSignedSubexp(ref br, (prev.M5 - (1 << 16)) >> 1, 12));
            }
            else
            {
                gm.M4 = -gm.M3;
                gm.M5 = gm.M2;
            }

            // AV1 §5.9.24 codes Y (idx 0) then X (idx 1); store canonically as M0=X, M1=Y for all models.
            gm.M1 = ReadSignedSubexp(ref br, prev.M1 >> shift, bits) * (1 << shift);
            gm.M0 = ReadSignedSubexp(ref br, prev.M0 >> shift, bits) * (1 << shift);
        }

        return true;
    }

    private static int ReadSignedSubexp(ref Av1BitReader br, int refVal, int nBits)
    {
        int mx = 1 << nBits;
        int low = -mx;
        int high = mx + 1;
        int range = high - low;
        int r = Math.Clamp(refVal, low, high - 1) - low;
        int v = DecodeSubexp(ref br, range);
        int u = (r << 1) <= range
            ? InverseRecenter(r, v)
            : range - 1 - InverseRecenter(range - 1 - r, v);
        return u + low;
    }

    private static int DecodeSubexp(ref Av1BitReader br, int numSyms)
    {
        const int k = 3;
        int i = 0, mk = 0;
        while (true)
        {
            int b2 = i != 0 ? k + i - 1 : k;
            int a = 1 << b2;
            if (numSyms <= mk + (3 * a))
                return (int)br.ReadNs((uint)(numSyms - mk)) + mk;
            if (br.ReadBit() != 0)
            {
                i++;
                mk += a;
            }
            else
            {
                return (int)br.ReadBits(b2) + mk;
            }
        }
    }

    private static int InverseRecenter(int r, int v)
    {
        if (v > 2 * r) return v;
        if ((v & 1) != 0) return r - ((v + 1) >> 1);
        return r + (v >> 1);
    }
}
