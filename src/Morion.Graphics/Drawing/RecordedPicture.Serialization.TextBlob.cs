using System.Runtime.InteropServices;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Drawing;

public sealed partial class RecordedPicture
{
    private static void WriteTextBlobs(ref FastBinaryWriter w, TextBlob[] blobs)
    {
        w.WriteInt32(blobs.Length);
        if (blobs.Length == 0) return;

        var uniqueFaces = new List<RegisteredFontFace>(4);
        var faceIndices = new Dictionary<RegisteredFontFace, int>(4);
        for (int b = 0; b < blobs.Length; b++)
        {
            IReadOnlyList<TextBlobRun> runs = blobs[b].Runs;
            for (int r = 0; r < runs.Count; r++)
            {
                RegisteredFontFace face = runs[r].Face;
                if (!faceIndices.ContainsKey(face))
                {
                    faceIndices[face] = uniqueFaces.Count;
                    uniqueFaces.Add(face);
                }
            }
        }

        w.WriteInt32(uniqueFaces.Count);
        for (int i = 0; i < uniqueFaces.Count; i++)
        {
            RegisteredFontFace face = uniqueFaces[i];
            w.WriteString(face.FamilyName ?? string.Empty);
            w.WriteInt32(face.Weight);
            w.WriteBool(face.Italic);
            w.WriteInt32((int)face.Width);
            w.WriteInt32(face.Font.FaceIndex);
            w.WriteString(face.Font.PostScriptName ?? string.Empty);

            bool inDefault = FontRegistry.Default.TryResolvePrimaryFont(face.FamilyName, face.Weight, face.Italic, out RegisteredFontFace? sys) &&
                             string.Equals(sys.Font.PostScriptName, face.Font.PostScriptName, StringComparison.Ordinal);
            if (inDefault)
            {
                w.WriteInt32(0);
            }
            else
            {
                byte[] raw = face.Font.RawFontBytes;
                w.WriteInt32(raw.Length);
                w.WriteBytes(raw);
            }
        }

        for (int b = 0; b < blobs.Length; b++)
        {
            TextBlob blob = blobs[b];
            WriteRectF(ref w, blob.Bounds);
            IReadOnlyList<TextBlobRun> runs = blob.Runs;
            w.WriteInt32(runs.Count);
            for (int r = 0; r < runs.Count; r++)
            {
                TextBlobRun run = runs[r];
                w.WriteInt32(faceIndices[run.Face]);
                w.WriteSingle(run.FontSize);
                w.WriteBool(run.SynthBold);
                w.WriteBool(run.SynthItalic);
                w.WriteInt32(run.GlyphIds.Length);
                if (BitConverter.IsLittleEndian) w.WriteBytes(MemoryMarshal.AsBytes(run.GlyphIds.AsSpan()));
                else for (int g = 0; g < run.GlyphIds.Length; g++) w.WriteUInt16(run.GlyphIds[g]);
                WritePointsArray(ref w, run.Positions);
                float[] vc = run.NormalizedVarCoords ?? [];
                w.WriteInt32(vc.Length);
                for (int v = 0; v < vc.Length; v++) w.WriteSingle(vc[v]);
            }
        }
    }

    private static TextBlob[] ReadTextBlobs(ref FastBinaryReader br)
    {
        int blobN = ReadBoundedCount(ref br, 4);
        if (blobN == 0) return [];

        int faceN = ReadBoundedCount(ref br, 16);
        var faces = new RegisteredFontFace?[faceN];
        for (int i = 0; i < faceN; i++)
        {
            string family = br.ReadString();
            int weight = br.ReadInt32();
            bool italic = br.ReadBool();
            var width = (FontWidth)br.ReadInt32();
            int faceIdx = br.ReadInt32();
            string psName = br.ReadString();
            int rawLen = ReadBoundedCount(ref br, 1);
            if (rawLen > 0)
            {
                byte[] raw = br.ReadBytes(rawLen).ToArray();
                if (TrueTypeFontParser.TryParse(raw, faceIdx, out ParsedFont? parsed) && parsed is not null)
                    faces[i] = new RegisteredFontFace(0, string.IsNullOrWhiteSpace(family) ? psName : family, weight, italic, parsed, width);
            }
            if (faces[i] is null && FontRegistry.Default.TryResolvePrimaryFont(family, weight, italic, out RegisteredFontFace? sys))
                faces[i] = sys;
        }

        var blobs = new TextBlob[blobN];
        for (int b = 0; b < blobN; b++)
        {
            RectF bounds = ReadRectF(ref br);
            int runN = ReadBoundedCount(ref br, 18);
            var runs = new List<TextBlobRun>(runN);
            for (int r = 0; r < runN; r++)
            {
                int fIdx = br.ReadInt32();
                float fontSize = br.ReadSingle();
                bool sBold = br.ReadBool(), sItalic = br.ReadBool();
                int gLen = ReadBoundedCount(ref br, 2);
                ushort[] gids = gLen > 0 ? new ushort[gLen] : [];
                if (gLen > 0)
                {
                    if (BitConverter.IsLittleEndian) br.ReadBytes(checked(gLen * 2)).CopyTo(MemoryMarshal.AsBytes(gids.AsSpan()));
                    else for (int g = 0; g < gLen; g++) gids[g] = br.ReadUInt16();
                }
                PointF[] pos = ReadPointsArray(ref br);
                int vLen = ReadBoundedCount(ref br, 4);
                float[]? vc = vLen > 0 ? new float[vLen] : null;
                if (vc is not null) for (int v = 0; v < vLen; v++) vc[v] = br.ReadSingle();

                if ((uint)fIdx < (uint)faces.Length && faces[fIdx] is { } vf && gids.Length == pos.Length)
                    runs.Add(new TextBlobRun(vf, fontSize, gids, pos, sBold, sItalic, vc));
            }
            blobs[b] = runs.Count > 0 ? new TextBlob(runs, bounds) : TextBlob.Empty;
        }
        return blobs;
    }
}
