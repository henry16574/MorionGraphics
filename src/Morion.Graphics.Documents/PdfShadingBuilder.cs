using System.Globalization;
using System.Text;

namespace Morion.Graphics.Documents;

/// <summary>建構 PDF 原生向量漸層 Shading (Type 2 Axial / Type 3 Radial) 與 ExtGState 透明度字典。</summary>
internal static class PdfShadingBuilder
{
    public static string BuildLinearGradientShadingDict(
        double x0, double y0, double x1, double y1,
        ReadOnlySpan<GradientStop> stops)
    {
        string fn = BuildGradientFunctionDict(stops);
        return string.Create(CultureInfo.InvariantCulture,
            $"<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [ {x0:0.####} {y0:0.####} {x1:0.####} {y1:0.####} ] /Extend [ true true ] /Function {fn} >>");
    }

    public static string BuildRadialGradientShadingDict(
        double fx, double fy, double fr,
        double cx, double cy, double r,
        ReadOnlySpan<GradientStop> stops)
    {
        string fn = BuildGradientFunctionDict(stops);
        return string.Create(CultureInfo.InvariantCulture,
            $"<< /ShadingType 3 /ColorSpace /DeviceRGB /Coords [ {Fmt(fx)} {Fmt(fy)} {Fmt(fr)} {Fmt(cx)} {Fmt(cy)} {Fmt(r)} ] /Extend [ true true ] /Function {fn} >>");
    }

    private static string BuildGradientFunctionDict(ReadOnlySpan<GradientStop> stops)
    {
        if (stops.Length == 0)
            return "<< /FunctionType 2 /Domain [ 0 1 ] /C0 [ 0 0 0 ] /C1 [ 1 1 1 ] /N 1 >>";

        if (stops.Length == 1)
        {
            Color c = stops[0].Color;
            return string.Create(CultureInfo.InvariantCulture,
                $"<< /FunctionType 2 /Domain [ 0 1 ] /C0 [ {Fmt(c.R / 255.0)} {Fmt(c.G / 255.0)} {Fmt(c.B / 255.0)} ] /C1 [ {Fmt(c.R / 255.0)} {Fmt(c.G / 255.0)} {Fmt(c.B / 255.0)} ] /N 1 >>");
        }

        if (stops.Length == 2 && stops[0].Offset <= 0.0001f && stops[1].Offset >= 0.9999f) { Color a = stops[0].Color, b = stops[1].Color; return string.Create(CultureInfo.InvariantCulture, $"<< /FunctionType 2 /Domain [ 0 1 ] /C0 [ {a.R / 255.0:0.####} {a.G / 255.0:0.####} {a.B / 255.0:0.####} ] /C1 [ {b.R / 255.0:0.####} {b.G / 255.0:0.####} {b.B / 255.0:0.####} ] /N 1 >>"); } var sorted = new List<GradientStop>(stops.Length + 2);
        foreach (GradientStop s in stops)
            sorted.Add(new GradientStop(Math.Clamp(s.Offset, 0f, 1f), s.Color));
        sorted.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));

        // Respect inset outer offsets by synthesizing flat clamping stops at 0 and 1
        if (sorted[0].Offset > 0.0001f)
            sorted.Insert(0, new GradientStop(0f, sorted[0].Color));
        if (sorted[^1].Offset < 0.9999f)
            sorted.Add(new GradientStop(1f, sorted[^1].Color));

        if (sorted.Count == 2)
        {
            Color c0 = sorted[0].Color, c1 = sorted[1].Color;
            return string.Create(CultureInfo.InvariantCulture,
                $"<< /FunctionType 2 /Domain [ 0 1 ] /C0 [ {Fmt(c0.R / 255.0)} {Fmt(c0.G / 255.0)} {Fmt(c0.B / 255.0)} ] /C1 [ {Fmt(c1.R / 255.0)} {Fmt(c1.G / 255.0)} {Fmt(c1.B / 255.0)} ] /N 1 >>");
        }

        // Build strictly increasing /Bounds for PDF 1.7 §7.10.4 Type 3 Stitching Function
        int segCount = sorted.Count - 1;
        var funcs = new StringBuilder();
        var bounds = new StringBuilder();
        var encode = new StringBuilder();
        double prevBound = 0.0;
        for (int i = 0; i < segCount; i++)
        {
            Color c0 = sorted[i].Color, c1 = sorted[i + 1].Color;
            if (i > 0) funcs.Append(' ');
            funcs.Append(CultureInfo.InvariantCulture,
                $"<< /FunctionType 2 /Domain [ 0 1 ] /C0 [ {Fmt(c0.R / 255.0)} {Fmt(c0.G / 255.0)} {Fmt(c0.B / 255.0)} ] /C1 [ {Fmt(c1.R / 255.0)} {Fmt(c1.G / 255.0)} {Fmt(c1.B / 255.0)} ] /N 1 >>");
            if (i > 0)
            {
                int remaining = segCount - 1 - i;
                double minBound = prevBound + 0.0001;
                double maxBound = 0.9999 - (remaining * 0.0001);
                double bound = minBound <= maxBound
                    ? Math.Clamp(sorted[i].Offset, minBound, maxBound)
                    : minBound;
                prevBound = bound;
                if (bounds.Length > 0) bounds.Append(' ');
                bounds.Append(Fmt(bound));
            }
            if (encode.Length > 0) encode.Append(' ');
            encode.Append("0 1");
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"<< /FunctionType 3 /Domain [ 0 1 ] /Functions [ {funcs} ] /Bounds [ {bounds} ] /Encode [ {encode} ] >>");
    }

    private static string Fmt(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
}
