using System.Globalization;

namespace Morion.Graphics.Vectors;

/// <summary>完整 SVG 路徑資料 (<c>M/L/H/V/C/S/Q/T/A/Z</c>，含大小寫相對指令與緊湊弧旗標) 解析器。</summary>
public static class SvgPathParser
{
    public static VectorPath ParsePath(
        ReadOnlySpan<char> pathData,
        float scaleX = 1f,
        float scaleY = 1f,
        float offsetX = 0f,
        float offsetY = 0f)
    {
        var path = new VectorPath();
        ParsePathInto(pathData, path, scaleX, scaleY, offsetX, offsetY);
        return path;
    }

    /// <summary>將 SVG 路徑資料直接解析寫入既有的 <paramref name="destination"/>（會先清空重設，免除重複配置 <see cref="VectorPath"/>）。</summary>
    public static void ParsePathInto(
        ReadOnlySpan<char> pathData,
        VectorPath destination,
        float scaleX = 1f,
        float scaleY = 1f,
        float offsetX = 0f,
        float offsetY = 0f)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Reset();
        VectorPath path = destination;
        if (pathData.IsEmpty) return;

        int i = 0;
        char cmd = '\0';
        char prevCmd = '\0';
        PointF cur = default, start = default, lastCubicCtrl = default, lastQuadCtrl = default;

        while (i < pathData.Length)
        {
            SkipDelims(pathData, ref i);
            if (i >= pathData.Length) break;

            if (char.IsLetter(pathData[i]))
            {
                cmd = pathData[i++];
                if (cmd is 'Z' or 'z')
                {
                    path.Close();
                    cur = start;
                    prevCmd = cmd;
                    continue;
                }
            }

            if (cmd == '\0') break;
            bool rel = char.IsLower(cmd);
            char upper = char.ToUpperInvariant(cmd);

            switch (upper)
            {
                case 'M':
                    if (!TryReadFloat(pathData, ref i, out float mx) || !TryReadFloat(pathData, ref i, out float my)) return;
                    cur = rel ? new PointF(cur.X + mx, cur.Y + my) : new PointF(mx, my);
                    start = cur;
                    path.MoveTo(Map(cur, scaleX, scaleY, offsetX, offsetY));
                    prevCmd = cmd;
                    cmd = rel ? 'l' : 'L';
                    break;

                case 'L':
                    if (!TryReadFloat(pathData, ref i, out float lx) || !TryReadFloat(pathData, ref i, out float ly)) return;
                    cur = rel ? new PointF(cur.X + lx, cur.Y + ly) : new PointF(lx, ly);
                    path.LineTo(Map(cur, scaleX, scaleY, offsetX, offsetY));
                    prevCmd = cmd;
                    break;

                case 'H':
                    if (!TryReadFloat(pathData, ref i, out float hx)) return;
                    cur = new PointF(rel ? cur.X + hx : hx, cur.Y);
                    path.LineTo(Map(cur, scaleX, scaleY, offsetX, offsetY));
                    prevCmd = cmd;
                    break;

                case 'V':
                    if (!TryReadFloat(pathData, ref i, out float vy)) return;
                    cur = new PointF(cur.X, rel ? cur.Y + vy : vy);
                    path.LineTo(Map(cur, scaleX, scaleY, offsetX, offsetY));
                    prevCmd = cmd;
                    break;

                case 'C':
                    if (!TryReadFloat(pathData, ref i, out float c1x) || !TryReadFloat(pathData, ref i, out float c1y) ||
                        !TryReadFloat(pathData, ref i, out float c2x) || !TryReadFloat(pathData, ref i, out float c2y) ||
                        !TryReadFloat(pathData, ref i, out float cx) || !TryReadFloat(pathData, ref i, out float cy)) return;
                    PointF p1 = rel ? new PointF(cur.X + c1x, cur.Y + c1y) : new PointF(c1x, c1y);
                    PointF p2 = rel ? new PointF(cur.X + c2x, cur.Y + c2y) : new PointF(c2x, c2y);
                    PointF p3 = rel ? new PointF(cur.X + cx, cur.Y + cy) : new PointF(cx, cy);
                    path.CubicTo(Map(p1, scaleX, scaleY, offsetX, offsetY), Map(p2, scaleX, scaleY, offsetX, offsetY), Map(p3, scaleX, scaleY, offsetX, offsetY));
                    lastCubicCtrl = p2;
                    cur = p3;
                    prevCmd = cmd;
                    break;

                case 'S':
                    if (!TryReadFloat(pathData, ref i, out float sc2x) || !TryReadFloat(pathData, ref i, out float sc2y) ||
                        !TryReadFloat(pathData, ref i, out float sx) || !TryReadFloat(pathData, ref i, out float sy)) return;
                    PointF sp1 = char.ToUpperInvariant(prevCmd) is 'C' or 'S'
                        ? new PointF((2f * cur.X) - lastCubicCtrl.X, (2f * cur.Y) - lastCubicCtrl.Y)
                        : cur;
                    PointF sp2 = rel ? new PointF(cur.X + sc2x, cur.Y + sc2y) : new PointF(sc2x, sc2y);
                    PointF sp3 = rel ? new PointF(cur.X + sx, cur.Y + sy) : new PointF(sx, sy);
                    path.CubicTo(Map(sp1, scaleX, scaleY, offsetX, offsetY), Map(sp2, scaleX, scaleY, offsetX, offsetY), Map(sp3, scaleX, scaleY, offsetX, offsetY));
                    lastCubicCtrl = sp2;
                    cur = sp3;
                    prevCmd = cmd;
                    break;

                case 'Q':
                    if (!TryReadFloat(pathData, ref i, out float q1x) || !TryReadFloat(pathData, ref i, out float q1y) ||
                        !TryReadFloat(pathData, ref i, out float qx) || !TryReadFloat(pathData, ref i, out float qy)) return;
                    PointF qp1 = rel ? new PointF(cur.X + q1x, cur.Y + q1y) : new PointF(q1x, q1y);
                    PointF qp2 = rel ? new PointF(cur.X + qx, cur.Y + qy) : new PointF(qx, qy);
                    path.QuadTo(Map(qp1, scaleX, scaleY, offsetX, offsetY), Map(qp2, scaleX, scaleY, offsetX, offsetY));
                    lastQuadCtrl = qp1;
                    cur = qp2;
                    prevCmd = cmd;
                    break;

                case 'T':
                    if (!TryReadFloat(pathData, ref i, out float tx) || !TryReadFloat(pathData, ref i, out float ty)) return;
                    PointF tp1 = char.ToUpperInvariant(prevCmd) is 'Q' or 'T'
                        ? new PointF((2f * cur.X) - lastQuadCtrl.X, (2f * cur.Y) - lastQuadCtrl.Y)
                        : cur;
                    PointF tp2 = rel ? new PointF(cur.X + tx, cur.Y + ty) : new PointF(tx, ty);
                    path.QuadTo(Map(tp1, scaleX, scaleY, offsetX, offsetY), Map(tp2, scaleX, scaleY, offsetX, offsetY));
                    lastQuadCtrl = tp1;
                    cur = tp2;
                    prevCmd = cmd;
                    break;

                case 'A':
                    if (!TryReadFloat(pathData, ref i, out float arx) || !TryReadFloat(pathData, ref i, out float ary) ||
                        !TryReadFloat(pathData, ref i, out float rot) || !TryReadFlag(pathData, ref i, out bool largeArc) ||
                        !TryReadFlag(pathData, ref i, out bool sweep) || !TryReadFloat(pathData, ref i, out float ax) ||
                        !TryReadFloat(pathData, ref i, out float ay)) return;
                    cur = rel ? new PointF(cur.X + ax, cur.Y + ay) : new PointF(ax, ay);
                    PointF mappedEnd = Map(cur, scaleX, scaleY, offsetX, offsetY);
                    bool flipParity = (scaleX < 0f) ^ (scaleY < 0f);
                    float mappedRot = flipParity ? -rot : rot;
                    bool mappedSweep = flipParity ? !sweep : sweep;
                    path.ArcTo(arx * MathF.Abs(scaleX), ary * MathF.Abs(scaleY), mappedRot, largeArc, mappedSweep, mappedEnd.X, mappedEnd.Y);
                    prevCmd = cmd;
                    break;

                default:
                    i++;
                    break;
            }
        }

        return;
    }

    public static void ParseContours(ReadOnlySpan<char> pathData, List<List<PointF>> contours, float scaleX = 1f, float scaleY = 1f, float offsetX = 0f, float offsetY = 0f)
    {
        ArgumentNullException.ThrowIfNull(contours);
        contours.Clear();
        if (pathData.IsEmpty) return;

        VectorPath path = ParsePath(pathData, scaleX, scaleY, offsetX, offsetY);
        List<VectorPath.FlattenedContour> flat = path.Flatten(0.35f);
        for (int c = 0; c < flat.Count; c++)
        {
            contours.Add(new List<PointF>(flat[c].Points));
        }
    }

    private static PointF Map(PointF pt, float sx, float sy, float ox, float oy) =>
        new(ox + (pt.X * sx), oy + (pt.Y * sy));

    private static void SkipDelims(ReadOnlySpan<char> s, ref int i)
    {
        while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ',')) i++;
    }

    private static bool TryReadFlag(ReadOnlySpan<char> s, ref int i, out bool flag)
    {
        SkipDelims(s, ref i);
        if (i < s.Length && s[i] is '0' or '1')
        {
            flag = s[i++] == '1';
            return true;
        }
        flag = false;
        return false;
    }

    private static bool TryReadFloat(ReadOnlySpan<char> s, ref int i, out float val)
    {
        SkipDelims(s, ref i);
        int start = i;
        if (i < s.Length && s[i] is '+' or '-') i++;
        bool dot = false;
        while (i < s.Length && (char.IsAsciiDigit(s[i]) || (s[i] == '.' && !dot)))
        {
            if (s[i] == '.') dot = true;
            i++;
        }
        if (i < s.Length && s[i] is 'e' or 'E')
        {
            int ePos = i++;
            if (i < s.Length && s[i] is '+' or '-') i++;
            if (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
            }
            else
            {
                i = ePos;
            }
        }

        if (i == start) { val = 0f; return false; }
        return float.TryParse(s[start..i], NumberStyles.Float, CultureInfo.InvariantCulture, out val);
    }
}
