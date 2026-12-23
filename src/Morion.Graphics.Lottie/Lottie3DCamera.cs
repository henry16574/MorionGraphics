namespace Morion.Graphics.Lottie;

/// <summary>
/// Lottie 3D 相機與 3D 圖層空間投影引擎：
/// 解析 After Effects 攝影機圖層（<c>ty: 13</c>、焦距 <c>pe</c>、2-Node Look-At <c>AnchorPoint</c> 與 1-Node Euler 方向）
/// 以及圖層 3D 變換鏈（<c>rx/ry/rz/or</c> + Z 軸位置），並投影為可用於光柵化透視縮放的 <see cref="Matrix3x3"/> 與畫家演算法深度值。
/// </summary>
internal readonly struct LottieCameraState
{
    public readonly Matrix4x4F ScreenPerspectiveView;
    public readonly float PerspectiveDistance;
    public readonly PointF ViewportCenter;

    public LottieCameraState(in Matrix4x4F screenPerspectiveView, float pe, PointF center)
    {
        ScreenPerspectiveView = screenPerspectiveView;
        PerspectiveDistance = pe;
        ViewportCenter = center;
    }

    public static LottieCameraState ResolveActiveCamera(
        LottieAnimation anim,
        IReadOnlyList<LottieLayer> layers,
        IReadOnlyDictionary<int, LottieLayer> byIndex,
        float frame)
    {
        float cx = anim.Width * 0.5f;
        float cy = anim.Height * 0.5f;
        float defaultPe = MathF.Max(100f, anim.Width * 1.38889f); // ~50mm AE camera focal distance

        LottieLayer? camLayer = null;
        for (int i = 0; i < layers.Count; i++)
        {
            LottieLayer l = layers[i];
            if (l.LayerType == LottieLayerType.Camera && !l.Hidden && frame >= l.InPoint && frame < l.OutPoint)
            {
                camLayer = l;
                break;
            }
        }

        if (camLayer is null)
        {
            Matrix4x4F defaultView = Matrix4x4F.CreateTranslation(-cx, -cy, defaultPe);
            Matrix4x4F screenPersp = BuildScreenPerspective(cx, cy, defaultPe);
            return new LottieCameraState(Matrix4x4F.Multiply(in screenPersp, in defaultView), defaultPe, new PointF(cx, cy));
        }

        float pe = camLayer.CameraPerspective > 1f
            ? camLayer.CameraPerspective
            : (camLayer.CameraPerspectiveProp is not null
                ? MathF.Max(10f, camLayer.CameraPerspectiveProp.EvaluateScalar(frame, anim, camLayer, byIndex, defaultPe))
                : defaultPe);

        var posCtx = new LottieExpressionContext(anim, camLayer, camLayer.Transform.Position, frame, byIndex);
        float[] posArr = camLayer.Transform.Position.EvaluateArray(frame, in posCtx);
        float ex = posArr.Length > 0 ? posArr[0] : cx;
        float ey = posArr.Length > 1 ? posArr[1] : cy;
        float ez = posArr.Length > 2 ? posArr[2] : -pe;

        var ancCtx = new LottieExpressionContext(anim, camLayer, camLayer.Transform.AnchorPoint, frame, byIndex);
        float[] ancArr = camLayer.Transform.AnchorPoint.EvaluateArray(frame, in ancCtx);
        float ax = camLayer.Transform.HasExplicitAnchor && ancArr.Length > 0 ? ancArr[0] : cx;
        float ay = camLayer.Transform.HasExplicitAnchor && ancArr.Length > 1 ? ancArr[1] : cy;
        float az = camLayer.Transform.HasExplicitAnchor && ancArr.Length > 2 ? ancArr[2] : 0f;

        if (camLayer.ParentIndex.HasValue && byIndex.TryGetValue(camLayer.ParentIndex.Value, out LottieLayer? camParent))
        {
            Matrix4x4F pMat = ComputeLayerWorldMatrix4x4(anim, camParent, byIndex, frame);
            (ex, ey, ez) = TransformVec3(in pMat, ex, ey, ez);
            if (camLayer.Transform.HasExplicitAnchor)
                (ax, ay, az) = TransformVec3(in pMat, ax, ay, az);
        }

        Matrix4x4F viewRot = ComputeCameraViewRotation(ex, ey, ez, ax, ay, az, camLayer.Transform, anim, camLayer, byIndex, frame);
        Matrix4x4F transEye = Matrix4x4F.CreateTranslation(-ex, -ey, -ez);
        Matrix4x4F viewMat = Matrix4x4F.Multiply(in viewRot, in transEye);
        Matrix4x4F perspMat = BuildScreenPerspective(cx, cy, pe);
        return new LottieCameraState(Matrix4x4F.Multiply(in perspMat, in viewMat), pe, new PointF(cx, cy));
    }

    public static Matrix4x4F ComputeLayerWorldMatrix4x4(
        LottieAnimation anim,
        LottieLayer layer,
        IReadOnlyDictionary<int, LottieLayer> byIndex,
        float frame)
    {
        Matrix4x4F result = EvaluateTransform4x4(anim, layer, layer.Transform, byIndex, frame);
        int guard = 0;
        int? parentIdx = layer.ParentIndex;
        while (parentIdx.HasValue && byIndex.TryGetValue(parentIdx.Value, out LottieLayer? parent) && guard++ < 16)
        {
            Matrix4x4F pXf = EvaluateTransform4x4(anim, parent, parent.Transform, byIndex, frame);
            result = Matrix4x4F.Multiply(in pXf, in result);
            parentIdx = parent.ParentIndex;
        }
        return result;
    }

    public bool TryProjectLayer(
        in Matrix4x4F layerWorld,
        out Matrix3x3 projected2D,
        out float centerDepthZ)
    {
        // Column M*v -> viewProjLayer maps local (lx, ly, 0, 1) to homogeneous (X, Y, Z, W)
        Matrix4x4F combined = Matrix4x4F.Multiply(in ScreenPerspectiveView, in layerWorld);
        // Evaluate W & depth at local origin (0, 0, 0) to sort & clip behind camera
        float centerW = combined.M44;
        centerDepthZ = centerW * PerspectiveDistance;
        if (centerDepthZ <= 1e-2f)
        {
            projected2D = Matrix3x3.Identity;
            return false;
        }

        projected2D = combined.ProjectToMatrix3x3();
        return true;
    }

    private static Matrix4x4F EvaluateTransform4x4(
        LottieAnimation anim,
        LottieLayer layer,
        LottieTransform tr,
        IReadOnlyDictionary<int, LottieLayer> byIndex,
        float frame)
    {
        float[] anc = tr.AnchorPoint.EvaluateArray(frame, new(anim, layer, tr.AnchorPoint, frame, byIndex));
        float[] pos = tr.Position.EvaluateArray(frame, new(anim, layer, tr.Position, frame, byIndex));
        float[] scl = tr.Scale.EvaluateArray(frame, new(anim, layer, tr.Scale, frame, byIndex));
        float[] ori = tr.Orientation.EvaluateArray(frame, new(anim, layer, tr.Orientation, frame, byIndex));
        float rx = tr.RotationX.EvaluateScalar(frame, anim, layer, byIndex, 0f);
        float ry = tr.RotationY.EvaluateScalar(frame, anim, layer, byIndex, 0f);
        float rz = tr.Rotation.EvaluateScalar(frame, anim, layer, byIndex, 0f);

        float ax = anc.Length > 0 ? anc[0] : 0f;
        float ay = anc.Length > 1 ? anc[1] : 0f;
        float az = anc.Length > 2 ? anc[2] : 0f;

        float px = pos.Length > 0 ? pos[0] : 0f;
        float py = pos.Length > 1 ? pos[1] : 0f;
        float pz = pos.Length > 2 ? pos[2] : 0f;

        float sx = (scl.Length > 0 ? scl[0] : 100f) * 0.01f;
        float sy = (scl.Length > 1 ? scl[1] : 100f) * 0.01f;
        float sz = (scl.Length > 2 ? scl[2] : 100f) * 0.01f;

        Matrix4x4F m = Matrix4x4F.CreateTranslation(-ax, -ay, -az);
        m = Matrix4x4F.Multiply(Matrix4x4F.CreateScale(sx, sy, sz), in m);
        if (MathF.Abs(rz) > 1e-4f) m = Matrix4x4F.Multiply(Matrix4x4F.CreateRotationZ(rz), in m);
        if (MathF.Abs(ry) > 1e-4f) m = Matrix4x4F.Multiply(Matrix4x4F.CreateRotationY(ry), in m);
        if (MathF.Abs(rx) > 1e-4f) m = Matrix4x4F.Multiply(Matrix4x4F.CreateRotationX(rx), in m);

        float ox = ori.Length > 0 ? ori[0] : 0f;
        float oy = ori.Length > 1 ? ori[1] : 0f;
        float oz = ori.Length > 2 ? ori[2] : 0f;
        if (MathF.Abs(oz) > 1e-4f) m = Matrix4x4F.Multiply(Matrix4x4F.CreateRotationZ(oz), in m);
        if (MathF.Abs(oy) > 1e-4f) m = Matrix4x4F.Multiply(Matrix4x4F.CreateRotationY(oy), in m);
        if (MathF.Abs(ox) > 1e-4f) m = Matrix4x4F.Multiply(Matrix4x4F.CreateRotationX(ox), in m);

        m = Matrix4x4F.Multiply(Matrix4x4F.CreateTranslation(px, py, pz), in m);
        return m;
    }

    private static Matrix4x4F ComputeCameraViewRotation(
        float ex, float ey, float ez, float ax, float ay, float az,
        LottieTransform camTr, LottieAnimation anim, LottieLayer camLayer, IReadOnlyDictionary<int, LottieLayer> byIndex, float frame)
    {
        float fx = ax - ex, fy = ay - ey, fz = az - ez;
        float fLen = MathF.Sqrt((fx * fx) + (fy * fy) + (fz * fz));

        Matrix4x4F lookAt = Matrix4x4F.Identity;
        if (fLen > 1e-4f)
        {
            fx /= fLen; fy /= fLen; fz /= fLen;
            // Forward x UpHint(0, -1, 0) -> Right (+X)
            float rx = fz, ry = 0f, rz = -fx;
            float rLen = MathF.Sqrt((rx * rx) + (ry * ry) + (rz * rz));
            if (rLen < 1e-4f)
            {
                rx = 1f; ry = 0f; rz = 0f;
            }
            else
            {
                rx /= rLen; ry /= rLen; rz /= rLen;
            }
            // Forward x Right -> Down (+Y)
            float dx = (fy * rz) - (fz * ry);
            float dy = (fz * rx) - (fx * rz);
            float dz = (fx * ry) - (fy * rx);

            lookAt = new Matrix4x4F(
                rx, ry, rz, 0f,
                dx, dy, dz, 0f,
                fx, fy, fz, 0f,
                0f, 0f, 0f, 1f);
        }

        float[] ori = camTr.Orientation.EvaluateArray(frame, new(anim, camLayer, camTr.Orientation, frame, byIndex));
        float ox = ori.Length > 0 ? ori[0] : 0f;
        float oy = ori.Length > 1 ? ori[1] : 0f;
        float oz = ori.Length > 2 ? ori[2] : 0f;
        float camRx = camTr.RotationX.EvaluateScalar(frame, anim, camLayer, byIndex, 0f);
        float camRy = camTr.RotationY.EvaluateScalar(frame, anim, camLayer, byIndex, 0f);
        float camRz = camTr.Rotation.EvaluateScalar(frame, anim, camLayer, byIndex, 0f);

        bool hasOri = MathF.Abs(ox) > 1e-4f || MathF.Abs(oy) > 1e-4f || MathF.Abs(oz) > 1e-4f;
        bool hasRot = MathF.Abs(camRx) > 1e-4f || MathF.Abs(camRy) > 1e-4f || MathF.Abs(camRz) > 1e-4f;
        if (hasOri || hasRot)
        {
            // Inverse of R = R_orient * R_euler(Rx*Ry*Rz) is Rz(-rz)*Ry(-ry)*Rx(-rx) * Rz(-oz)*Ry(-oy)*Rx(-ox)
            Matrix4x4F invRot = Matrix4x4F.Identity;
            if (hasOri)
            {
                if (MathF.Abs(ox) > 1e-4f) invRot = Matrix4x4F.Multiply(Matrix4x4F.CreateRotationX(-ox), in invRot);
                if (MathF.Abs(oy) > 1e-4f) invRot = Matrix4x4F.Multiply(Matrix4x4F.CreateRotationY(-oy), in invRot);
                if (MathF.Abs(oz) > 1e-4f) invRot = Matrix4x4F.Multiply(Matrix4x4F.CreateRotationZ(-oz), in invRot);
            }
            if (hasRot)
            {
                if (MathF.Abs(camRx) > 1e-4f) invRot = Matrix4x4F.Multiply(Matrix4x4F.CreateRotationX(-camRx), in invRot);
                if (MathF.Abs(camRy) > 1e-4f) invRot = Matrix4x4F.Multiply(Matrix4x4F.CreateRotationY(-camRy), in invRot);
                if (MathF.Abs(camRz) > 1e-4f) invRot = Matrix4x4F.Multiply(Matrix4x4F.CreateRotationZ(-camRz), in invRot);
            }
            return Matrix4x4F.Multiply(in invRot, in lookAt);
        }
        return lookAt;
    }

    private static Matrix4x4F BuildScreenPerspective(float cx, float cy, float pe)
    {
        float invPe = 1f / MathF.Max(1f, pe);
        return new Matrix4x4F(
            1f, 0f, cx * invPe, 0f,
            0f, 1f, cy * invPe, 0f,
            0f, 0f, 1f, 0f,
            0f, 0f, invPe, 0f);
    }

    private static (float X, float Y, float Z) TransformVec3(in Matrix4x4F m, float x, float y, float z) => (
        (m.M11 * x) + (m.M12 * y) + (m.M13 * z) + m.M14,
        (m.M21 * x) + (m.M22 * y) + (m.M23 * z) + m.M24,
        (m.M31 * x) + (m.M32 * y) + (m.M33 * z) + m.M34);
}
