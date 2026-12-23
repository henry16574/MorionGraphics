namespace Morion.Graphics.Vectors;

public sealed partial class VectorPath
{
    public void AddRect(RectF rect)
    {
        if (rect.IsEmpty) return;
        MoveTo(rect.Left, rect.Top);
        LineTo(rect.Right, rect.Top);
        LineTo(rect.Right, rect.Bottom);
        LineTo(rect.Left, rect.Bottom);
        Close();
    }

    public void AddRoundRect(RectF rect, float radius) =>
        AddRoundRect(new RoundRect(rect, radius));

    public void AddRoundRect(in RoundRect rrect)
    {
        RectF r = rrect.Rect;
        if (r.IsEmpty) return;
        if (rrect.IsRect)
        {
            AddRect(r);
            return;
        }

        const float w = 0.70710678f; // sqrt(2)/2 用於精確四分之一圓錐弧
        MoveTo(r.Left + rrect.TopLeft.Rx, r.Top);
        LineTo(r.Right - rrect.TopRight.Rx, r.Top);
        if (!rrect.TopRight.IsZero)
            ConicTo(r.Right, r.Top, r.Right, r.Top + rrect.TopRight.Ry, w);

        LineTo(r.Right, r.Bottom - rrect.BottomRight.Ry);
        if (!rrect.BottomRight.IsZero)
            ConicTo(r.Right, r.Bottom, r.Right - rrect.BottomRight.Rx, r.Bottom, w);

        LineTo(r.Left + rrect.BottomLeft.Rx, r.Bottom);
        if (!rrect.BottomLeft.IsZero)
            ConicTo(r.Left, r.Bottom, r.Left, r.Bottom - rrect.BottomLeft.Ry, w);

        LineTo(r.Left, r.Top + rrect.TopLeft.Ry);
        if (!rrect.TopLeft.IsZero)
            ConicTo(r.Left, r.Top, r.Left + rrect.TopLeft.Rx, r.Top, w);

        Close();
    }

    public void AddOval(RectF oval)
    {
        if (oval.IsEmpty) return;
        float rx = oval.Width * 0.5f;
        float ry = oval.Height * 0.5f;
        float cx = oval.MidX;
        float cy = oval.MidY;
        const float k = 0.55228475f; // 4*(sqrt(2)-1)/3
        float kx = rx * k;
        float ky = ry * k;

        MoveTo(cx + rx, cy);
        CubicTo(cx + rx, cy + ky, cx + kx, cy + ry, cx, cy + ry);
        CubicTo(cx - kx, cy + ry, cx - rx, cy + ky, cx - rx, cy);
        CubicTo(cx - rx, cy - ky, cx - kx, cy - ry, cx, cy - ry);
        CubicTo(cx + kx, cy - ry, cx + rx, cy - ky, cx + rx, cy);
        Close();
    }

    public void AddCircle(float cx, float cy, float radius)
    {
        if (radius <= 0f) return;
        AddOval(new RectF(cx - radius, cy - radius, radius * 2f, radius * 2f));
    }

    public void AddPolygon(ReadOnlySpan<PointF> points, bool close = true)
    {
        if (points.IsEmpty) return;
        MoveTo(points[0]);
        for (int i = 1; i < points.Length; i++)
        {
            LineTo(points[i]);
        }
        if (close) Close();
    }

    public void AddArc(RectF oval, float startAngleDegrees, float sweepAngleDegrees, bool useCenter = false)
    {
        if (oval.IsEmpty || MathF.Abs(sweepAngleDegrees) < 1e-4f) return;
        if (MathF.Abs(sweepAngleDegrees) >= 360f)
        {
            AddOval(oval);
            return;
        }

        float rx = oval.Width * 0.5f;
        float ry = oval.Height * 0.5f;
        float cx = oval.MidX;
        float cy = oval.MidY;

        float startRad = startAngleDegrees * (MathF.PI / 180f);
        float sweepRad = sweepAngleDegrees * (MathF.PI / 180f);
        int segs = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(sweepAngleDegrees) / 45f));
        float delta = sweepRad / segs;

        PointF pStart = new(cx + (rx * MathF.Cos(startRad)), cy + (ry * MathF.Sin(startRad)));
        if (useCenter)
        {
            MoveTo(cx, cy);
            LineTo(pStart);
        }
        else
        {
            MoveTo(pStart);
        }

        float weight = MathF.Cos(delta * 0.5f);
        for (int i = 0; i < segs; i++)
        {
            float a0 = startRad + (i * delta);
            float a1 = a0 + delta;
            float am = (a0 + a1) * 0.5f;
            float invCos = 1f / MathF.Max(1e-4f, weight);
            PointF ctrl = new(cx + (rx * invCos * MathF.Cos(am)), cy + (ry * invCos * MathF.Sin(am)));
            PointF end = new(cx + (rx * MathF.Cos(a1)), cy + (ry * MathF.Sin(a1)));
            ConicTo(ctrl, end, weight);
        }

        if (useCenter) Close();
    }

    /// <summary>實作 W3C SVG F.6.5 / F.6.6 橢圓弧端點參數化轉中心弧段。</summary>
    public void ArcTo(float rx, float ry, float xAxisRotationDegrees, bool largeArc, bool sweep, float x, float y)
    {
        EnsureMoveTo();
        PointF p0 = GetCurrentPointOrDefault();
        if (MathF.Abs(p0.X - x) < 1e-5f && MathF.Abs(p0.Y - y) < 1e-5f) return;

        rx = MathF.Abs(rx);
        ry = MathF.Abs(ry);
        if (rx < 1e-5f || ry < 1e-5f)
        {
            LineTo(x, y);
            return;
        }

        float phi = xAxisRotationDegrees * (MathF.PI / 180f);
        float cosPhi = MathF.Cos(phi), sinPhi = MathF.Sin(phi);
        float dx2 = (p0.X - x) * 0.5f;
        float dy2 = (p0.Y - y) * 0.5f;
        float x1p = (cosPhi * dx2) + (sinPhi * dy2);
        float y1p = (-sinPhi * dx2) + (cosPhi * dy2);

        float rxSq = rx * rx, rySq = ry * ry;
        float x1pSq = x1p * x1p, y1pSq = y1p * y1p;
        float lambda = (x1pSq / rxSq) + (y1pSq / rySq);
        if (lambda > 1f)
        {
            float s = MathF.Sqrt(lambda);
            rx *= s;
            ry *= s;
            rxSq = rx * rx;
            rySq = ry * ry;
        }

        float num = MathF.Max(0f, (rxSq * rySq) - (rxSq * y1pSq) - (rySq * x1pSq));
        float den = (rxSq * y1pSq) + (rySq * x1pSq);
        float factor = den > 1e-10f ? MathF.Sqrt(num / den) : 0f;
        if (largeArc == sweep) factor = -factor;

        float cxp = factor * ((rx * y1p) / ry);
        float cyp = factor * (-(ry * x1p) / rx);
        float cx = (cosPhi * cxp) - (sinPhi * cyp) + ((p0.X + x) * 0.5f);
        float cy = (sinPhi * cxp) + (cosPhi * cyp) + ((p0.Y + y) * 0.5f);

        float ux = (x1p - cxp) / rx, uy = (y1p - cyp) / ry;
        float vx = (-x1p - cxp) / rx, vy = (-y1p - cyp) / ry;

        float theta1 = VectorAngle(1f, 0f, ux, uy);
        float dTheta = VectorAngle(ux, uy, vx, vy);
        if (!sweep && dTheta > 0f) dTheta -= 2f * MathF.PI;
        else if (sweep && dTheta < 0f) dTheta += 2f * MathF.PI;

        int segs = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(dTheta) / (MathF.PI * 0.25f)));
        float delta = dTheta / segs;
        float weight = MathF.Cos(delta * 0.5f);
        float invCos = 1f / MathF.Max(1e-4f, weight);

        for (int i = 0; i < segs; i++)
        {
            float a1 = theta1 + ((i + 1) * delta);
            float am = theta1 + ((i + 0.5f) * delta);
            PointF ctrl = TransformArcPoint(cx, cy, rx, ry, cosPhi, sinPhi, invCos * MathF.Cos(am), invCos * MathF.Sin(am));
            PointF end = i == segs - 1
                ? new PointF(x, y)
                : TransformArcPoint(cx, cy, rx, ry, cosPhi, sinPhi, MathF.Cos(a1), MathF.Sin(a1));
            ConicTo(ctrl, end, weight);
        }
    }

    public void AddPath(VectorPath other, in Transform2D? transform = null)
    {
        ArgumentNullException.ThrowIfNull(other);
        Transform2D xf = transform ?? Transform2D.Identity;
        bool useXf = !xf.IsIdentity;
        int ptIdx = 0;
        int conicIdx = 0;

        for (int v = 0; v < other._verbCount; v++)
        {
            switch (other._verbs[v])
            {
                case PathVerb.MoveTo:
                    MoveTo(MapPt(other._points[ptIdx++], useXf, in xf));
                    break;
                case PathVerb.LineTo:
                    LineTo(MapPt(other._points[ptIdx++], useXf, in xf));
                    break;
                case PathVerb.QuadTo:
                    QuadTo(MapPt(other._points[ptIdx], useXf, in xf), MapPt(other._points[ptIdx + 1], useXf, in xf));
                    ptIdx += 2;
                    break;
                case PathVerb.ConicTo:
                    ConicTo(MapPt(other._points[ptIdx], useXf, in xf), MapPt(other._points[ptIdx + 1], useXf, in xf), other._conicWeights[conicIdx++]);
                    ptIdx += 2;
                    break;
                case PathVerb.CubicTo:
                    CubicTo(MapPt(other._points[ptIdx], useXf, in xf), MapPt(other._points[ptIdx + 1], useXf, in xf), MapPt(other._points[ptIdx + 2], useXf, in xf));
                    ptIdx += 3;
                    break;
                case PathVerb.Close:
                    Close();
                    break;
            }
        }
    }

    private PointF GetCurrentPointOrDefault()
    {
        if (_verbCount == 0) return default;
        if (_verbs[_verbCount - 1] == PathVerb.Close) return _lastMoveTo;
        return _pointCount > 0 ? _points[_pointCount - 1] : default;
    }

    private static PointF MapPt(PointF p, bool apply, in Transform2D xf) => apply ? xf.TransformPoint(p) : p;

    private static PointF TransformArcPoint(float cx, float cy, float rx, float ry, float cosPhi, float sinPhi, float ex, float ey)
    {
        float lx = rx * ex, ly = ry * ey;
        return new PointF(cx + (cosPhi * lx) - (sinPhi * ly), cy + (sinPhi * lx) + (cosPhi * ly));
    }

    private static float VectorAngle(float ux, float uy, float vx, float vy)
    {
        float dot = (ux * vx) + (uy * vy);
        float len = MathF.Sqrt(((ux * ux) + (uy * uy)) * ((vx * vx) + (vy * vy)));
        float cos = len > 1e-10f ? Math.Clamp(dot / len, -1f, 1f) : 1f;
        float ang = MathF.Acos(cos);
        return ((ux * vy) - (uy * vx)) < 0f ? -ang : ang;
    }
}
