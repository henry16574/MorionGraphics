using System.Globalization;
using System.Text;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Documents;

public sealed partial class PdfDocumentWriter
{
    private void SerializeExtendedPdfOp(
        StringBuilder sb,
        in DrawOp op,
        CommandBuffer buf,
        float ph,
        ref List<(string Name, int ObjId)>? pageXObjects,
        ref List<(string Name, int ObjId)>? pageShadings,
        ref List<(string Name, double Alpha)>? pageExtGs,
        Stack<float> alphaStack,
        ref int qDepth)
    {
        switch (op.Kind)
        {
            case DrawOpKind.PushPerspectiveMatrix:
            {
                Matrix3x3 m = buf.GetMatrix3x3(op.ResourceIndex);
                float invW = MathF.Abs(m.Persp2) > 1e-6f ? 1f / m.Persp2 : 1f;
                var t = new Transform2D(m.ScaleX * invW, m.SkewY * invW, m.SkewX * invW, m.ScaleY * invW, m.TransX * invW, m.TransY * invW);
                float m12 = t.M12 == 0f ? 0f : -t.M12;
                float m21 = t.M21 == 0f ? 0f : -t.M21;
                float e = t.Tx + (ph * t.M21);
                float f = (ph * (1f - t.M22)) - t.Ty;
                sb.Append("q\n");
                sb.Append(CultureInfo.InvariantCulture, $"{t.M11:0.####} {m12:0.####} {m21:0.####} {t.M22:0.####} {e:0.##} {f:0.##} cm\n");
                _pdfTransformStack.Push(Transform2D.Multiply(t, _pdfTransformStack.Peek()));
                qDepth++;
                break;
            }

            case DrawOpKind.PushClipRoundRect:
            {
                CommandBuffer.RoundRectPairPayload pair = buf.GetRoundRectPair(op.ResourceIndex);
                RoundRect outer = pair.Outer;
                var path = new VectorPath();
                path.AddRoundRect(in outer);
                EmitPdfClipPath(sb, path, ph, (ClipOperation)op.IntParamA, ref qDepth);
                break;
            }

            case DrawOpKind.PushClipPath:
            {
                VectorPath clipPath = buf.GetPath(op.ResourceIndex);
                EmitPdfClipPath(sb, clipPath, ph, (ClipOperation)op.IntParamA, ref qDepth);
                break;
            }

            case DrawOpKind.PushClipRegion:
            {
                Region region = buf.GetRegion(op.ResourceIndex);
                sb.Append("q\n");
                qDepth++;
                if ((ClipOperation)op.IntParamA == ClipOperation.Difference)
                    AppendDifferencePageBoundsPdf(sb, ph);
                foreach (RectI ri in region.Rects)
                {
                    if (!ri.IsEmpty)
                        sb.Append(CultureInfo.InvariantCulture, $"{ri.Left} {ph - ri.Bottom} {ri.Width} {ri.Height} re ");
                }
                sb.Append((ClipOperation)op.IntParamA == ClipOperation.Difference ? "W* n\n" : "W n\n");
                break;
            }

            case DrawOpKind.SaveLayer:
            {
                float nextA = alphaStack.Peek() * Math.Clamp(op.Opacity, 0f, 1f);
                alphaStack.Push(nextA);
                sb.Append('q');
                qDepth++;
                if (op.Opacity < 0.999f)
                {
                    string gsName = RegisterExtGState(ref pageExtGs, nextA);
                    sb.Append(CultureInfo.InvariantCulture, $" /{gsName} gs");
                }
                sb.Append('\n');
                if (op.FlagA && !op.Bounds.IsEmpty)
                    sb.Append(CultureInfo.InvariantCulture, $"{op.Bounds.X:0.##} {ph - op.Bounds.Bottom:0.##} {op.Bounds.Width:0.##} {op.Bounds.Height:0.##} re W n\n");
                break;
            }

            case DrawOpKind.RestoreLayer:
                if (alphaStack.Count > 1) alphaStack.Pop();
                if (qDepth > 0) { sb.Append("Q\n"); qDepth--; }
                break;

            case DrawOpKind.DrawRoundRect:
            {
                CommandBuffer.RoundRectPairPayload pair = buf.GetRoundRectPair(op.ResourceIndex);
                RoundRect outer = pair.Outer;
                Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
                var vp = new VectorPath();
                vp.AddRoundRect(in outer);
                EmitPdfPaintedPath(sb, vp, paint, ph, ref pageShadings, ref pageExtGs, alphaStack);
                break;
            }

            case DrawOpKind.DrawDRRect:
            {
                CommandBuffer.RoundRectPairPayload pair = buf.GetRoundRectPair(op.ResourceIndex);
                RoundRect outer = pair.Outer;
                RoundRect inner = pair.Inner;
                Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
                var vp = new VectorPath { FillType = PathFillType.EvenOdd };
                vp.AddRoundRect(in outer);
                vp.AddRoundRect(in inner);
                EmitPdfPaintedPath(sb, vp, paint, ph, ref pageShadings, ref pageExtGs, alphaStack);
                break;
            }

            case DrawOpKind.DrawArc:
            {
                Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
                var vp = new VectorPath();
                vp.AddArc(op.Bounds, op.ScalarA, op.ScalarB, op.FlagA);
                EmitPdfPaintedPath(sb, vp, paint, ph, ref pageShadings, ref pageExtGs, alphaStack);
                break;
            }

            case DrawOpKind.DrawPoints:
            {
                ReadOnlySpan<PointF> pts = buf.GetPoints(op.DataOffset, op.DataLength);
                if (pts.IsEmpty) break;
                Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
                PointMode mode = (PointMode)op.IntParamA;
                var vp = new VectorPath();
                if (mode == PointMode.Lines)
                {
                    for (int i = 0; i + 1 < pts.Length; i += 2) { vp.MoveTo(pts[i]); vp.LineTo(pts[i + 1]); }
                    Paint sp = paint.Clone(); sp.IsStroke = true;
                    EmitPdfPaintedPath(sb, vp, sp, ph, ref pageShadings, ref pageExtGs, alphaStack);
                }
                else if (mode == PointMode.Polygon)
                {
                    vp.MoveTo(pts[0]);
                    for (int i = 1; i < pts.Length; i++) vp.LineTo(pts[i]);
                    Paint sp = paint.Clone(); sp.IsStroke = true;
                    EmitPdfPaintedPath(sb, vp, sp, ph, ref pageShadings, ref pageExtGs, alphaStack);
                }
                else
                {
                    float r = MathF.Max(0.5f, paint.StrokeWidth * 0.5f);
                    foreach (PointF p in pts) vp.AddOval(new RectF(p.X - r, p.Y - r, r * 2f, r * 2f));
                    Paint fp = paint.Clone(); fp.IsStroke = false;
                    EmitPdfPaintedPath(sb, vp, fp, ph, ref pageShadings, ref pageExtGs, alphaStack);
                }
                break;
            }

            case DrawOpKind.DrawRegion:
            {
                Region region = buf.GetRegion(op.ResourceIndex);
                Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
                var vp = new VectorPath();
                foreach (RectI ri in region.Rects)
                {
                    if (!ri.IsEmpty) vp.AddRect(new RectF(ri.Left, ri.Top, ri.Width, ri.Height));
                }
                EmitPdfPaintedPath(sb, vp, paint, ph, ref pageShadings, ref pageExtGs, alphaStack);
                break;
            }

            case DrawOpKind.DrawSvgPath:
            {
                ReadOnlySpan<char> pathData = buf.GetChars(op.TextOffset, op.TextLength);
                float sx = op.Bounds.Width / MathF.Max(1f, op.ScalarA);
                float sy = op.Bounds.Height / MathF.Max(1f, op.ScalarB);
                VectorPath parsed = SvgPathParser.ParsePath(pathData, sx, sy, op.Bounds.X, op.Bounds.Y);
                if (parsed.IsEmpty) break;
                var paint = new Paint { Color = op.Color, IsStroke = op.FlagA, StrokeWidth = op.StrokeWidth };
                EmitPdfPaintedPath(sb, parsed, paint, ph, ref pageShadings, ref pageExtGs, alphaStack);
                break;
            }

            case DrawOpKind.DrawQrCode:
            {
                QrCodeMatrix matrix = buf.GetQrCode(op.ResourceIndex);
                if (op.SecondaryColor.A > 0)
                {
                    bool pushedBg = BeginColorAlpha(sb, op.SecondaryColor.A, alphaStack, ref pageExtGs);
                    AppendRgbFill(sb, op.SecondaryColor);
                    AppendRoundedRectPath(sb, op.Bounds, ph, 0f);
                    sb.Append("f\n");
                    if (pushedBg) sb.Append("Q\n");
                }
                if (matrix.Size > 0 && !op.Bounds.IsEmpty && op.Color.A > 0)
                {
                    int quiet = op.IntParamA;
                    int total = matrix.Size + (quiet * 2);
                    float mw = op.Bounds.Width / total, mh = op.Bounds.Height / total;
                    bool pushedFg = BeginColorAlpha(sb, op.Color.A, alphaStack, ref pageExtGs);
                    AppendRgbFill(sb, op.Color);
                    for (int row = 0; row < matrix.Size; row++)
                    {
                        float yTop = op.Bounds.Top + ((row + quiet) * mh);
                        int col = 0;
                        while (col < matrix.Size)
                        {
                            if (!matrix.GetModule(row, col)) { col++; continue; }
                            int start = col;
                            while (col < matrix.Size && matrix.GetModule(row, col)) col++;
                            float x0 = op.Bounds.Left + ((start + quiet) * mw);
                            float rw = (col - start) * mw;
                            sb.Append(CultureInfo.InvariantCulture, $"{x0:0.##} {ph - (yTop + mh):0.##} {rw:0.##} {mh:0.##} re ");
                        }
                    }
                    sb.Append("f\n");
                    if (pushedFg) sb.Append("Q\n");
                }
                break;
            }

            case DrawOpKind.DrawTextBlob:
            {
                TextBlob blob = buf.GetTextBlob(op.ResourceIndex);
                Paint paint = buf.GetPaint(op.SecondaryResourceIndex);
                if (paint.Color.A == 0) break;
                bool pushed = BeginColorAlpha(sb, paint.Color.A, alphaStack, ref pageExtGs);
                AppendRgbFill(sb, paint.Color);
                foreach (TextBlobRun run in blob.Runs)
                {
                    if (run.GlyphIds.Length == 0 || run.Face?.Font is null) continue; (string fTag, PdfEmbeddedFontManager fMgr) = ResolveFontManager(run.Face.Font);
                    for (int i = 0; i < run.GlyphIds.Length; i++)
                    {
                        _ = run.Face.Font.TryGetCodePointForGlyphId(run.GlyphIds[i], out int cp);
                        ushort subGid = fMgr.RegisterDirectGlyph(run.GlyphIds[i], cp);
                        float gx = op.Bounds.X + run.Positions[i].X;
                        float gy = ph - (op.Bounds.Y + run.Positions[i].Y);
                        if (fMgr.HasUsedGlyphs)
                            sb.Append(CultureInfo.InvariantCulture, $"BT /{fTag} {run.FontSize:0.##} Tf {gx:0.##} {gy:0.##} Td <{subGid:X4}> Tj ET\n");
                        else
                            sb.Append(CultureInfo.InvariantCulture, $"BT /F1 {run.FontSize:0.##} Tf {gx:0.##} {gy:0.##} Td (?) Tj ET\n");
                    }
                }
                if (pushed) sb.Append("Q\n");
                break;
            }
        }
    }

    private void AppendDifferencePageBoundsPdf(StringBuilder sb, float ph)
    {
        Transform2D active = _pdfTransformStack.Count > 0 ? _pdfTransformStack.Peek() : Transform2D.Identity;
        if (!active.IsIdentity && active.TryInvert(out Transform2D inv))
        {
            RectF local = inv.MapRect(new RectF(0f, 0f, _activeW, ph));
            sb.Append(CultureInfo.InvariantCulture, $"{local.Left:0.##} {ph - local.Bottom:0.##} {local.Width:0.##} {local.Height:0.##} re ");
            return;
        }
        sb.Append(CultureInfo.InvariantCulture, $"0 0 {_activeW:0.##} {ph:0.##} re ");
    }

    private void EmitPdfClipPath(StringBuilder sb, VectorPath path, float ph, ClipOperation op, ref int qDepth)
    {
        sb.Append("q\n");
        qDepth++;
        if (op == ClipOperation.Difference)
            AppendDifferencePageBoundsPdf(sb, ph);
        if (!path.IsEmpty)
            AppendVectorPathPdf(sb, path, ph);
        bool evenOdd = op == ClipOperation.Difference || path.FillType is PathFillType.EvenOdd or PathFillType.InverseEvenOdd;
        sb.Append(evenOdd ? "W* n\n" : "W n\n");
    }

    private void EmitPdfPaintedPath(
        StringBuilder sb,
        VectorPath vp,
        Paint paint,
        float ph,
        ref List<(string Name, int ObjId)>? pageShadings,
        ref List<(string Name, double Alpha)>? pageExtGs,
        Stack<float> alphaStack)
    {
        if (vp.IsEmpty) return;

        if (!paint.IsStroke && paint.Shader is LinearGradientShader or RadialGradientShader)
        {
            string shDict;
            if (paint.Shader is LinearGradientShader lin)
            {
                shDict = PdfShadingBuilder.BuildLinearGradientShadingDict(
                    lin.Start.X, ph - lin.Start.Y, lin.End.X, ph - lin.End.Y, [.. lin.Stops]);
            }
            else
            {
                var rad = (RadialGradientShader)paint.Shader;
                shDict = PdfShadingBuilder.BuildRadialGradientShadingDict(
                    rad.Center.X, ph - rad.Center.Y, 0.0, rad.Center.X, ph - rad.Center.Y, Math.Max(1.0, rad.Radius), [.. rad.Stops]);
            }
            int shId = _nextObjectId++;
            _shadings.Add((shId, shDict));
            string shName = $"Sh{shId}";
            (pageShadings ??= []).Add((shName, shId));
            sb.Append("q ");
            AppendVectorPathPdf(sb, vp, ph);
            string clipOp = vp.FillType is PathFillType.EvenOdd or PathFillType.InverseEvenOdd ? "W* n" : "W n";
            sb.Append(CultureInfo.InvariantCulture, $"{clipOp} /{shName} sh Q\n");
            return;
        }

        bool pushed = BeginColorAlpha(sb, paint.Color.A, alphaStack, ref pageExtGs);
        if (paint.IsStroke)
        {
            AppendRgbStroke(sb, paint.Color, paint.StrokeWidth);
            int cap = paint.StrokeCap switch { StrokeCap.Round => 1, StrokeCap.Square => 2, _ => 0 };
            int join = paint.StrokeJoin switch { StrokeJoin.Round => 1, StrokeJoin.Bevel => 2, _ => 0 };
            sb.Append(CultureInfo.InvariantCulture, $"{cap} J {join} j {MathF.Max(1f, paint.MiterLimit):0.##} M\n");
            if (paint.PathEffect is DashPathEffect dash && dash.Intervals.Length > 0)
            {
                sb.Append('[');
                for (int i = 0; i < dash.Intervals.Length; i++)
                {
                    if (i > 0) sb.Append(' ');
                    sb.Append(CultureInfo.InvariantCulture, $"{MathF.Max(0f, dash.Intervals[i]):0.##}");
                }
                sb.Append(CultureInfo.InvariantCulture, $"] {dash.Phase:0.##} d\n");
            }
        }
        else
        {
            AppendRgbFill(sb, paint.Color);
        }
        AppendVectorPathPdf(sb, vp, ph);
        sb.Append(paint.IsStroke ? "S\n" : (vp.FillType is PathFillType.EvenOdd or PathFillType.InverseEvenOdd ? "f*\n" : "f\n"));
        if (pushed) sb.Append("Q\n");
    }

    private void EmitPdfDrawImage(
        StringBuilder sb,
        in DrawOp op,
        CommandBuffer buf,
        float ph,
        ref List<(string Name, int ObjId)>? pageXObjects,
        ref List<(string Name, double Alpha)>? pageExtGs,
        Stack<float> alphaStack)
    {
        RgbaImage img = buf.GetImage(op.ResourceIndex);
        if (img.Width <= 0 || img.Height <= 0 || op.Bounds.IsEmpty) return;

        int imgObjId = RegisterPdfImage(img);
        string resName = $"Im{imgObjId}";
        pageXObjects ??= [];
        if (!pageXObjects.Exists(x => x.Name == resName)) pageXObjects.Add((resName, imgObjId));

        float effAlpha = op.Opacity;
        if (op.Kind == DrawOpKind.DrawImageSampling && op.SecondaryResourceIndex >= 0)
            effAlpha *= buf.GetPaint(op.SecondaryResourceIndex).Color.A / 255f;
        byte alphaByte = (byte)Math.Clamp(MathF.Round(effAlpha * 255f), 0, 255);

        sb.Append("q\n");
        if (alphaByte < 255)
        {
            string gsName = RegisterExtGState(ref pageExtGs, alphaStack.Peek() * (alphaByte / 255f));
            sb.Append(CultureInfo.InvariantCulture, $"/{gsName} gs\n");
        }

        RectF dst = op.Bounds;
        RectF src = op.SecondaryBounds;
        bool hasCrop = !src.IsEmpty && (src.X > 0.01f || src.Y > 0.01f || MathF.Abs(src.Width - img.Width) > 0.01f || MathF.Abs(src.Height - img.Height) > 0.01f);
        if (hasCrop)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{dst.X:0.##} {ph - dst.Bottom:0.##} {dst.Width:0.##} {dst.Height:0.##} re W n\n");
            float sx = dst.Width / MathF.Max(1e-3f, src.Width);
            float sy = dst.Height / MathF.Max(1e-3f, src.Height);
            float srcXOff = op.FlagA ? (img.Width - src.Right) : src.X;
            float srcYOff = op.FlagB ? (img.Height - src.Bottom) : src.Y;
            dst = new RectF(dst.X - (srcXOff * sx), dst.Y - (srcYOff * sy), img.Width * sx, img.Height * sy);
        }

        float mW = op.FlagA ? -dst.Width : dst.Width;
        float mH = op.FlagB ? -dst.Height : dst.Height;
        float tx = op.FlagA ? dst.Right : dst.X;
        float ty = op.FlagB ? ph - dst.Y : ph - dst.Bottom;
        sb.Append(CultureInfo.InvariantCulture, $"{mW:0.##} 0 0 {mH:0.##} {tx:0.##} {ty:0.##} cm /{resName} Do Q\n");
    }

    private static string FormatPdfTextString(string s)
    {
        if (string.IsNullOrEmpty(s)) return "()";
        bool pureAscii = true;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c < 0x20 || c > 0x7E)
            {
                if (c is not ('\r' or '\n' or '\t')) { pureAscii = false; break; }
            }
        }
        if (pureAscii) return "(" + EscapePdfString(s) + ")";

        var sb = new StringBuilder(s.Length * 4 + 6);
        sb.Append("<FEFF");
        foreach (byte b in Encoding.BigEndianUnicode.GetBytes(s))
            sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
        sb.Append('>');
        return sb.ToString();
    }
}
