using Morion.Graphics.Vectors;

namespace Morion.Graphics.Drawing;

public sealed partial class RecordedPicture
{
    private static void WritePathEffect(ref FastBinaryWriter w, PathEffect? pe)
    {
        switch (pe)
        {
            case null: w.WriteByte(0); break;
            case DashPathEffect dpe:
                w.WriteByte(1); w.WriteSingle(dpe.Phase); w.WriteInt32(dpe.Intervals.Length);
                for (int i = 0; i < dpe.Intervals.Length; i++) w.WriteSingle(dpe.Intervals[i]);
                break;
            case CornerPathEffect cpe: w.WriteByte(2); w.WriteSingle(cpe.Radius); break;
            case DiscretePathEffect disc:
                w.WriteByte(3); w.WriteSingle(disc.SegmentLength); w.WriteSingle(disc.Deviation); w.WriteUInt32(disc.Seed);
                break;
            case TrimPathEffect tr:
                w.WriteByte(4); w.WriteSingle(tr.Start); w.WriteSingle(tr.Stop); w.WriteBool(tr.Inverted);
                break;
            case Path1DPathEffect p1d:
                w.WriteByte(5); WritePath(ref w, p1d.Stamp); w.WriteSingle(p1d.Advance); w.WriteSingle(p1d.Phase); w.WriteByte((byte)p1d.Style);
                break;
            case Path2DPathEffect p2d:
                w.WriteByte(6); Transform2D m2 = p2d.Matrix; WriteTransform2D(ref w, in m2); WritePath(ref w, p2d.StampPath);
                break;
            case Line2DPathEffect l2d:
                w.WriteByte(7); w.WriteSingle(l2d.Width); Transform2D lm = l2d.Matrix; WriteTransform2D(ref w, in lm);
                break;
            case ComposePathEffect cp:
                w.WriteByte(8); WritePathEffect(ref w, cp.Outer); WritePathEffect(ref w, cp.Inner);
                break;
            case SumPathEffect sm:
                w.WriteByte(9); WritePathEffect(ref w, sm.First); WritePathEffect(ref w, sm.Second);
                break;
            default: w.WriteByte(0); break;
        }
    }

    private static PathEffect? ReadPathEffect(ref FastBinaryReader br, int depth = 0)
    {
        if (depth > 32) throw new InvalidDataException("PathEffect nesting depth exceeded.");
        byte tag = br.ReadByte();
        switch (tag)
        {
            case 0: return null;
            case 1:
                float phase = br.ReadSingle(); int len = ReadBoundedCount(ref br, 4);
                float[] iv = new float[len]; for (int i = 0; i < len; i++) iv[i] = br.ReadSingle();
                return new DashPathEffect(iv, phase);
            case 2: return new CornerPathEffect(br.ReadSingle());
            case 3: return new DiscretePathEffect(br.ReadSingle(), br.ReadSingle(), br.ReadUInt32());
            case 4: return new TrimPathEffect(br.ReadSingle(), br.ReadSingle(), br.ReadBool());
            case 5: return new Path1DPathEffect(ReadPath(ref br), br.ReadSingle(), br.ReadSingle(), (Path1DStyle)br.ReadByte());
            case 6: Transform2D m6 = ReadTransform2D(ref br); return new Path2DPathEffect(in m6, ReadPath(ref br));
            case 7: float lw = br.ReadSingle(); Transform2D m7 = ReadTransform2D(ref br); return new Line2DPathEffect(lw, in m7);
            case 8:
                PathEffect? o = ReadPathEffect(ref br, depth + 1), inn = ReadPathEffect(ref br, depth + 1);
                return o is not null && inn is not null ? new ComposePathEffect(o, inn) : o ?? inn;
            case 9:
                PathEffect? f = ReadPathEffect(ref br, depth + 1), s = ReadPathEffect(ref br, depth + 1);
                return f is not null && s is not null ? new SumPathEffect(f, s) : f ?? s;
            default: throw new InvalidDataException($"Unknown serialized PathEffect tag: {tag}.");
        }
    }
}
