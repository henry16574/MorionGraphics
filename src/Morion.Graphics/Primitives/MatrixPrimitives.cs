namespace Morion.Graphics;

/// <summary>3×3 齊次 2D 透視變換矩陣（支援仿射與投影變換）。</summary>
public readonly record struct Matrix3x3(
    float ScaleX, float SkewX, float TransX,
    float SkewY, float ScaleY, float TransY,
    float Persp0, float Persp1, float Persp2)
{
    public static Matrix3x3 Identity => new(
        1f, 0f, 0f,
        0f, 1f, 0f,
        0f, 0f, 1f);

    public bool IsIdentity =>
        MathF.Abs(ScaleX - 1f) < 1e-5f && MathF.Abs(ScaleY - 1f) < 1e-5f && MathF.Abs(Persp2 - 1f) < 1e-5f &&
        MathF.Abs(SkewX) < 1e-5f && MathF.Abs(TransX) < 1e-5f &&
        MathF.Abs(SkewY) < 1e-5f && MathF.Abs(TransY) < 1e-5f &&
        MathF.Abs(Persp0) < 1e-5f && MathF.Abs(Persp1) < 1e-5f;

    public bool HasPerspective =>
        MathF.Abs(Persp0) > 1e-6f || MathF.Abs(Persp1) > 1e-6f || MathF.Abs(Persp2 - 1f) > 1e-5f;

    public static Matrix3x3 FromTransform2D(in Transform2D xf) => new(
        xf.M11, xf.M21, xf.Tx,
        xf.M12, xf.M22, xf.Ty,
        0f, 0f, 1f);

    public bool TryToTransform2D(out Transform2D xf)
    {
        if (HasPerspective)
        {
            xf = default;
            return false;
        }
        xf = new Transform2D(ScaleX, SkewY, SkewX, ScaleY, TransX, TransY);
        return true;
    }

    public static Matrix3x3 CreateTranslation(float dx, float dy) => new(
        1f, 0f, dx,
        0f, 1f, dy,
        0f, 0f, 1f);

    public static Matrix3x3 CreateScale(float sx, float sy, float cx = 0f, float cy = 0f) => new(
        sx, 0f, cx * (1f - sx),
        0f, sy, cy * (1f - sy),
        0f, 0f, 1f);

    public static Matrix3x3 CreateSkew(float kx, float ky, float cx = 0f, float cy = 0f) => new(
        1f, kx, -cy * kx,
        ky, 1f, -cx * ky,
        0f, 0f, 1f);

    public static Matrix3x3 CreateRotationDegrees(float degrees, float cx = 0f, float cy = 0f) =>
        FromTransform2D(Transform2D.CreateRotationDegrees(degrees, cx, cy));

    public static Matrix3x3 CreatePerspective(float persp0, float persp1, float persp2 = 1f) => new(
        1f, 0f, 0f,
        0f, 1f, 0f,
        persp0, persp1, persp2);

    public static Matrix3x3 Multiply(in Matrix3x3 a, in Matrix3x3 b) => new(
        (a.ScaleX * b.ScaleX) + (a.SkewX * b.SkewY) + (a.TransX * b.Persp0),
        (a.ScaleX * b.SkewX) + (a.SkewX * b.ScaleY) + (a.TransX * b.Persp1),
        (a.ScaleX * b.TransX) + (a.SkewX * b.TransY) + (a.TransX * b.Persp2),

        (a.SkewY * b.ScaleX) + (a.ScaleY * b.SkewY) + (a.TransY * b.Persp0),
        (a.SkewY * b.SkewX) + (a.ScaleY * b.ScaleY) + (a.TransY * b.Persp1),
        (a.SkewY * b.TransX) + (a.ScaleY * b.TransY) + (a.TransY * b.Persp2),

        (a.Persp0 * b.ScaleX) + (a.Persp1 * b.SkewY) + (a.Persp2 * b.Persp0),
        (a.Persp0 * b.SkewX) + (a.Persp1 * b.ScaleY) + (a.Persp2 * b.Persp1),
        (a.Persp0 * b.TransX) + (a.Persp1 * b.TransY) + (a.Persp2 * b.Persp2));

    public float Determinant =>
        (ScaleX * ((ScaleY * Persp2) - (TransY * Persp1))) -
        (SkewX * ((SkewY * Persp2) - (TransY * Persp0))) +
        (TransX * ((SkewY * Persp1) - (ScaleY * Persp0)));

    public bool TryInvert(out Matrix3x3 inverse)
    {
        float c00 = (ScaleY * Persp2) - (TransY * Persp1);
        float c01 = -((SkewY * Persp2) - (TransY * Persp0));
        float c02 = (SkewY * Persp1) - (ScaleY * Persp0);
        float det = (ScaleX * c00) + (SkewX * c01) + (TransX * c02);
        if (MathF.Abs(det) < 1e-12f)
        {
            inverse = default;
            return false;
        }

        float inv = 1f / det;
        float c10 = -((SkewX * Persp2) - (TransX * Persp1));
        float c11 = (ScaleX * Persp2) - (TransX * Persp0);
        float c12 = -((ScaleX * Persp1) - (SkewX * Persp0));
        float c20 = (SkewX * TransY) - (TransX * ScaleY);
        float c21 = -((ScaleX * TransY) - (TransX * SkewY));
        float c22 = (ScaleX * ScaleY) - (SkewX * SkewY);

        inverse = new Matrix3x3(
            c00 * inv, c10 * inv, c20 * inv,
            c01 * inv, c11 * inv, c21 * inv,
            c02 * inv, c12 * inv, c22 * inv);
        return true;
    }

    public PointF TransformPoint(PointF p)
    {
        float x = (ScaleX * p.X) + (SkewX * p.Y) + TransX;
        float y = (SkewY * p.X) + (ScaleY * p.Y) + TransY;
        float w = (Persp0 * p.X) + (Persp1 * p.Y) + Persp2;
        if (MathF.Abs(w) > 1e-6f && MathF.Abs(w - 1f) > 1e-6f)
        {
            float invW = 1f / w;
            return new PointF(x * invW, y * invW);
        }
        return new PointF(x, y);
    }

    public bool TryProjectPoint(PointF p, out PointF projected, float minW = 1e-4f)
    {
        float w = (Persp0 * p.X) + (Persp1 * p.Y) + Persp2;
        if (w <= minW)
        {
            projected = default;
            return false;
        }
        float x = (ScaleX * p.X) + (SkewX * p.Y) + TransX;
        float y = (SkewY * p.X) + (ScaleY * p.Y) + TransY;
        if (MathF.Abs(w - 1f) > 1e-6f)
        {
            float invW = 1f / w;
            projected = new PointF(x * invW, y * invW);
        }
        else
        {
            projected = new PointF(x, y);
        }
        return true;
    }

    public RectF MapRect(RectF r)
    {
        if (IsIdentity) return r;
        PointF p0 = TransformPoint(new PointF(r.Left, r.Top));
        PointF p1 = TransformPoint(new PointF(r.Right, r.Top));
        PointF p2 = TransformPoint(new PointF(r.Right, r.Bottom));
        PointF p3 = TransformPoint(new PointF(r.Left, r.Bottom));
        float minX = MathF.Min(MathF.Min(p0.X, p1.X), MathF.Min(p2.X, p3.X));
        float minY = MathF.Min(MathF.Min(p0.Y, p1.Y), MathF.Min(p2.Y, p3.Y));
        float maxX = MathF.Max(MathF.Max(p0.X, p1.X), MathF.Max(p2.X, p3.X));
        float maxY = MathF.Max(MathF.Max(p0.Y, p1.Y), MathF.Max(p2.Y, p3.Y));
        return new RectF(minX, minY, maxX - minX, maxY - minY);
    }

    /// <summary>計算將來源矩形映射至任意四邊形頂點的透視變換矩陣（TL, TR, BR, BL）。</summary>
    public static bool TryMapRectToQuad(RectF src, PointF tl, PointF tr, PointF br, PointF bl, out Matrix3x3 matrix)
    {
        if (src.IsEmpty)
        {
            matrix = default;
            return false;
        }

        // 先將單位正方形 [0,1]^2 映射至目標四邊形
        float dx1 = tr.X - br.X;
        float dx2 = bl.X - br.X;
        float dx3 = tl.X - tr.X + br.X - bl.X;
        float dy1 = tr.Y - br.Y;
        float dy2 = bl.Y - br.Y;
        float dy3 = tl.Y - tr.Y + br.Y - bl.Y;

        float denom = (dx1 * dy2) - (dx2 * dy1);
        if (MathF.Abs(denom) < 1e-8f)
        {
            matrix = default;
            return false;
        }

        float p0 = ((dx3 * dy2) - (dx2 * dy3)) / denom;
        float p1 = ((dx1 * dy3) - (dx3 * dy1)) / denom;
        var unitToQuad = new Matrix3x3(
            (tr.X - tl.X) + (p0 * tr.X), (bl.X - tl.X) + (p1 * bl.X), tl.X,
            (tr.Y - tl.Y) + (p0 * tr.Y), (bl.Y - tl.Y) + (p1 * bl.Y), tl.Y,
            p0, p1, 1f);

        var rectToUnit = new Matrix3x3(
            1f / src.Width, 0f, -src.X / src.Width,
            0f, 1f / src.Height, -src.Y / src.Height,
            0f, 0f, 1f);

        matrix = Multiply(unitToQuad, rectToUnit);
        return true;
    }
}

/// <summary>4×4 3D 變換矩陣（對應 Skia SKM44，可投影為 3×3 2D 透視矩陣）。</summary>
public readonly record struct Matrix4x4F(
    float M11, float M12, float M13, float M14,
    float M21, float M22, float M23, float M24,
    float M31, float M32, float M33, float M34,
    float M41, float M42, float M43, float M44)
{
    public static Matrix4x4F Identity => new(
        1f, 0f, 0f, 0f,
        0f, 1f, 0f, 0f,
        0f, 0f, 1f, 0f,
        0f, 0f, 0f, 1f);

    public static Matrix4x4F CreateTranslation(float dx, float dy, float dz) => new(
        1f, 0f, 0f, dx,
        0f, 1f, 0f, dy,
        0f, 0f, 1f, dz,
        0f, 0f, 0f, 1f);

    public static Matrix4x4F CreateScale(float sx, float sy, float sz = 1f) => new(
        sx, 0f, 0f, 0f,
        0f, sy, 0f, 0f,
        0f, 0f, sz, 0f,
        0f, 0f, 0f, 1f);

    public static Matrix4x4F CreateRotationX(float degrees)
    {
        float r = degrees * (MathF.PI / 180f);
        float c = MathF.Cos(r), s = MathF.Sin(r);
        return new(
            1f, 0f, 0f, 0f,
            0f, c, -s, 0f,
            0f, s, c, 0f,
            0f, 0f, 0f, 1f);
    }

    public static Matrix4x4F CreateRotationY(float degrees)
    {
        float r = degrees * (MathF.PI / 180f);
        float c = MathF.Cos(r), s = MathF.Sin(r);
        return new(
            c, 0f, s, 0f,
            0f, 1f, 0f, 0f,
            -s, 0f, c, 0f,
            0f, 0f, 0f, 1f);
    }

    public static Matrix4x4F CreateRotationZ(float degrees)
    {
        float r = degrees * (MathF.PI / 180f);
        float c = MathF.Cos(r), s = MathF.Sin(r);
        return new(
            c, -s, 0f, 0f,
            s, c, 0f, 0f,
            0f, 0f, 1f, 0f,
            0f, 0f, 0f, 1f);
    }

    public static Matrix4x4F CreatePerspective(float near, float far, float fovYDegrees)
    {
        float rad = Math.Clamp(fovYDegrees, 1f, 179f) * (MathF.PI / 180f);
        float cot = 1f / MathF.Tan(rad * 0.5f);
        float denom = near - far;
        if (MathF.Abs(denom) < 1e-5f) denom = denom <= 0f ? -1e-5f : 1e-5f;
        float nf = 1f / denom;
        return new(
            cot, 0f, 0f, 0f,
            0f, cot, 0f, 0f,
            0f, 0f, (far + near) * nf, 2f * far * near * nf,
            0f, 0f, -1f, 0f);
    }

    public static Matrix4x4F Multiply(in Matrix4x4F a, in Matrix4x4F b) => new(
        (a.M11 * b.M11) + (a.M12 * b.M21) + (a.M13 * b.M31) + (a.M14 * b.M41),
        (a.M11 * b.M12) + (a.M12 * b.M22) + (a.M13 * b.M32) + (a.M14 * b.M42),
        (a.M11 * b.M13) + (a.M12 * b.M23) + (a.M13 * b.M33) + (a.M14 * b.M43),
        (a.M11 * b.M14) + (a.M12 * b.M24) + (a.M13 * b.M34) + (a.M14 * b.M44),

        (a.M21 * b.M11) + (a.M22 * b.M21) + (a.M23 * b.M31) + (a.M24 * b.M41),
        (a.M21 * b.M12) + (a.M22 * b.M22) + (a.M23 * b.M32) + (a.M24 * b.M42),
        (a.M21 * b.M13) + (a.M22 * b.M23) + (a.M23 * b.M33) + (a.M24 * b.M43),
        (a.M21 * b.M14) + (a.M22 * b.M24) + (a.M23 * b.M34) + (a.M24 * b.M44),

        (a.M31 * b.M11) + (a.M32 * b.M21) + (a.M33 * b.M31) + (a.M34 * b.M41),
        (a.M31 * b.M12) + (a.M32 * b.M22) + (a.M33 * b.M32) + (a.M34 * b.M42),
        (a.M31 * b.M13) + (a.M32 * b.M23) + (a.M33 * b.M33) + (a.M34 * b.M43),
        (a.M31 * b.M14) + (a.M32 * b.M24) + (a.M33 * b.M34) + (a.M34 * b.M44),

        (a.M41 * b.M11) + (a.M42 * b.M21) + (a.M43 * b.M31) + (a.M44 * b.M41),
        (a.M41 * b.M12) + (a.M42 * b.M22) + (a.M43 * b.M32) + (a.M44 * b.M42),
        (a.M41 * b.M13) + (a.M42 * b.M23) + (a.M43 * b.M33) + (a.M44 * b.M43),
        (a.M41 * b.M14) + (a.M42 * b.M24) + (a.M43 * b.M34) + (a.M44 * b.M44));

    /// <summary>去除 Z 軸行與列，投影為 2D 齊次透視矩陣 <see cref="Matrix3x3"/>。</summary>
    public Matrix3x3 ProjectToMatrix3x3() => new(
        M11, M12, M14,
        M21, M22, M24,
        M41, M42, M44);
}
