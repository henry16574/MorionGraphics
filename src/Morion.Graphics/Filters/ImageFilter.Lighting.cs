using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Filters;

public readonly record struct Point3F(float X, float Y, float Z);

public abstract partial class ImageFilter
{
    public static ImageFilter CreateDistantLitDiffuse(Point3F direction, Color lightColor, float surfaceScale, float kd, ImageFilter? input = null) =>
        new LightingImageFilter(LightKind.Distant, true, direction, default, 0f, 180f, lightColor, surfaceScale, kd, 0f, input);

    public static ImageFilter CreatePointLitDiffuse(Point3F location, Color lightColor, float surfaceScale, float kd, ImageFilter? input = null) =>
        new LightingImageFilter(LightKind.Point, true, default, location, 0f, 180f, lightColor, surfaceScale, kd, 0f, input);

    public static ImageFilter CreateSpotLitDiffuse(Point3F location, Point3F target, float specularExponent, float cutoffAngle, Color lightColor, float surfaceScale, float kd, ImageFilter? input = null) =>
        new LightingImageFilter(LightKind.Spot, true, target, location, specularExponent, cutoffAngle, lightColor, surfaceScale, kd, 0f, input);

    public static ImageFilter CreateDistantLitSpecular(Point3F direction, Color lightColor, float surfaceScale, float ks, float shininess, ImageFilter? input = null) =>
        new LightingImageFilter(LightKind.Distant, false, direction, default, shininess, 180f, lightColor, surfaceScale, ks, shininess, input);

    public static ImageFilter CreatePointLitSpecular(Point3F location, Color lightColor, float surfaceScale, float ks, float shininess, ImageFilter? input = null) =>
        new LightingImageFilter(LightKind.Point, false, default, location, shininess, 180f, lightColor, surfaceScale, ks, shininess, input);

    public static ImageFilter CreateSpotLitSpecular(Point3F location, Point3F target, float specularExponent, float cutoffAngle, Color lightColor, float surfaceScale, float ks, float shininess, ImageFilter? input = null) =>
        new LightingImageFilter(LightKind.Spot, false, target, location, specularExponent, cutoffAngle, lightColor, surfaceScale, ks, shininess, input);

    /// <summary>執行單列平行光漫射運算（自動分派 AVX2 / Vector128 / Scalar，供測試與基準量測呼叫）。</summary>
    internal static void ProcessDistantDiffuseRowForTest(
        byte[] s, byte[] dst, int w, int h, int y,
        float gradScale, Point3F l, float rScale, float gScale, float bScale) =>
        LightingImageFilter.ProcessDistantDiffuseRow(s, dst, w, h, y, gradScale, l, rScale, gScale, bScale);

    /// <summary>執行跨平台 4-px <see cref="Vector128{T}"/> 平行光漫射運算（供測試與基準量測呼叫）。</summary>
    internal static void ProcessDistantDiffuseRowVector128ForTest(
        byte[] s, byte[] dst, int w, int h, int y,
        float gradScale, Point3F l, float rScale, float gScale, float bScale) =>
        LightingImageFilter.ProcessDistantDiffuseRowVector128(s, dst, w, h, y, gradScale, l, rScale, gScale, bScale);

    private enum LightKind { Distant, Point, Spot }

    private sealed class LightingImageFilter(
        LightKind kind, bool isDiffuse, Point3F dirOrTarget, Point3F location,
        float spotExp, float cutoffDeg, Color lightColor, float surfaceScale, float kFactor, float shininess, ImageFilter? input) : ImageFilter
    {
        internal override void WritePayload(ref Drawing.RecordedPicture.FastBinaryWriter w)
        {
            w.WriteByte(14);
            w.WriteByte((byte)kind);
            w.WriteBool(isDiffuse);
            w.WriteSingle(dirOrTarget.X); w.WriteSingle(dirOrTarget.Y); w.WriteSingle(dirOrTarget.Z);
            w.WriteSingle(location.X); w.WriteSingle(location.Y); w.WriteSingle(location.Z);
            w.WriteSingle(spotExp); w.WriteSingle(cutoffDeg);
            Drawing.RecordedPicture.WriteColor(ref w, lightColor);
            w.WriteSingle(surfaceScale); w.WriteSingle(kFactor); w.WriteSingle(shininess);
            WriteTo(ref w, input);
        }
        public override bool TryProcessInto(RgbaImage source, byte[] destinationRgba, out bool hasNonOpaqueAlpha)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destinationRgba);
            RgbaImage src = input is not null ? input.Process(source) : source;
            int need = checked(src.Width * src.Height * 4);
            if (destinationRgba.Length < need)
            {
                hasNonOpaqueAlpha = false;
                return false;
            }
            ProcessIntoCore(src, destinationRgba, out hasNonOpaqueAlpha);
            return true;
        }

        public override RgbaImage Process(RgbaImage source)
        {
            RgbaImage src = input is not null ? input.Process(source) : source;
            int w = src.Width, h = src.Height;
            byte[] dst = GC.AllocateUninitializedArray<byte>(w * h * 4);
            ProcessIntoCore(src, dst, out bool hasAlpha);
            return new RgbaImage(w, h, dst, hasAlpha);
        }

        private void ProcessIntoCore(RgbaImage src, byte[] dst, out bool hasNonOpaqueAlpha)
        {
            int w = src.Width, h = src.Height;
            if (w <= 0 || h <= 0)
            {
                hasNonOpaqueAlpha = false;
                return;
            }
            byte[] s = src.RgbaPixels;
            float lr = lightColor.R / 255f, lg = lightColor.G / 255f, lb = lightColor.B / 255f;
            float cosCutoff = MathF.Cos(Math.Clamp(cutoffDeg, 0f, 180f) * (MathF.PI / 180f));

            Point3F spotDir = Normalize(new Point3F(dirOrTarget.X - location.X, dirOrTarget.Y - location.Y, dirOrTarget.Z - location.Z));
            Point3F distantDir = Normalize(dirOrTarget);
            bool parallel = MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread && (long)w * h >= 4096 && Environment.ProcessorCount > 1;

            if (kind == LightKind.Distant && isDiffuse)
            {
                float rScale = lr * kFactor * 255f;
                float gScale = lg * kFactor * 255f;
                float bScale = lb * kFactor * 255f;
                float gradScale = -surfaceScale * (0.5f / 255f);

                if (parallel)
                {
                    ProcessDistantDiffuseParallel(s, dst, w, h, gradScale, distantDir, rScale, gScale, bScale);
                }
                else
                {
                    for (int y = 0; y < h; y++)
                        ProcessDistantDiffuseRow(s, dst, w, h, y, gradScale, distantDir, rScale, gScale, bScale);
                }
                hasNonOpaqueAlpha = false;
                return;
            }

            if (parallel)
            {
                ProcessGeneralLightingParallel(s, dst, w, h, lr, lg, lb, cosCutoff, spotDir, distantDir);
            }
            else
            {
                for (int y = 0; y < h; y++)
                    ProcessGeneralLightingRow(s, dst, w, h, y, lr, lg, lb, cosCutoff, spotDir, distantDir);
            }

            hasNonOpaqueAlpha = !isDiffuse;
        }

        private static void ProcessDistantDiffuseParallel(
            byte[] s, byte[] dst, int w, int h, float gradScale, Point3F distantDir, float rScale, float gScale, float bScale)
        {
            int bands = Math.Min(h, Environment.ProcessorCount * 2);
            int rowsPerBand = (h + bands - 1) / bands;
            int numBands = (h + rowsPerBand - 1) / rowsPerBand;
            Parallel.For(0, numBands, b =>
            {
                int y0 = b * rowsPerBand;
                int y1 = Math.Min(h, y0 + rowsPerBand);
                for (int y = y0; y < y1; y++)
                    ProcessDistantDiffuseRow(s, dst, w, h, y, gradScale, distantDir, rScale, gScale, bScale);
            });
        }

        private void ProcessGeneralLightingParallel(
            byte[] s, byte[] dst, int w, int h, float lr, float lg, float lb, float cosCutoff, Point3F spotDir, Point3F distantDir)
        {
            int bands = Math.Min(h, Environment.ProcessorCount * 2);
            int rowsPerBand = (h + bands - 1) / bands;
            int numBands = (h + rowsPerBand - 1) / rowsPerBand;
            Parallel.For(0, numBands, b =>
            {
                int y0 = b * rowsPerBand;
                int y1 = Math.Min(h, y0 + rowsPerBand);
                for (int y = y0; y < y1; y++)
                    ProcessGeneralLightingRow(s, dst, w, h, y, lr, lg, lb, cosCutoff, spotDir, distantDir);
            });
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void ProcessDistantDiffuseRow(
            byte[] s, byte[] dst, int w, int h, int y,
            float gradScale, Point3F l, float rScale, float gScale, float bScale)
        {
            if (w <= 0 || h <= 0)
                return;
            int stride = w * 4;
            int rowOff = y * stride;
            int topOff = Math.Max(0, y - 1) * stride;
            int botOff = Math.Min(h - 1, y + 1) * stride;

            ref byte sBase = ref MemoryMarshal.GetArrayDataReference(s);
            ref byte dRow = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dst), rowOff);

            // 左邊界 x = 0
            ComputeDistantDiffuseScalarPixel(ref sBase, ref dRow, rowOff, topOff, botOff, w, 0, gradScale, l, rScale, gScale, bScale);

            int x = 1;
            int intEnd = w - 1;
            bool paramsBounded = float.IsFinite(gradScale) && MathF.Abs(gradScale) <= 1e15f
                && float.IsFinite(l.X) && MathF.Abs(l.X) <= 1e15f
                && float.IsFinite(l.Y) && MathF.Abs(l.Y) <= 1e15f
                && float.IsFinite(l.Z) && MathF.Abs(l.Z) <= 1e15f
                && float.IsFinite(rScale) && MathF.Abs(rScale) <= 1e30f
                && float.IsFinite(gScale) && MathF.Abs(gScale) <= 1e30f
                && float.IsFinite(bScale) && MathF.Abs(bScale) <= 1e30f;

            if (paramsBounded && BitConverter.IsLittleEndian && Avx2.IsSupported && intEnd - x >= 8)
            {
                Vector256<float> vGrad = Vector256.Create(gradScale);
                Vector256<float> vLx = Vector256.Create(l.X);
                Vector256<float> vLy = Vector256.Create(l.Y);
                Vector256<float> vLz = Vector256.Create(l.Z);
                Vector256<float> vOne = Vector256.Create(1f);
                Vector256<float> vHalf = Vector256.Create(0.5f);
                Vector256<float> vOneHalf = Vector256.Create(1.5f);
                Vector256<float> vZero = Vector256<float>.Zero;
                Vector256<float> v255 = Vector256.Create(255f);
                Vector256<float> vR = Vector256.Create(rScale);
                Vector256<float> vG = Vector256.Create(gScale);
                Vector256<float> vB = Vector256.Create(bScale);
                Vector256<int> vAlpha = Vector256.Create(unchecked((int)0xFF000000));

                int limit8 = intEnd - 8;
                for (; x <= limit8; x += 8)
                {
                    int xOff = x * 4;
                    Vector256<float> aL = Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(Unsafe.ReadUnaligned<Vector256<uint>>(ref Unsafe.Add(ref sBase, rowOff + xOff - 4)), 24).AsInt32());
                    Vector256<float> aR = Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(Unsafe.ReadUnaligned<Vector256<uint>>(ref Unsafe.Add(ref sBase, rowOff + xOff + 4)), 24).AsInt32());
                    Vector256<float> aT = Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(Unsafe.ReadUnaligned<Vector256<uint>>(ref Unsafe.Add(ref sBase, topOff + xOff)), 24).AsInt32());
                    Vector256<float> aB = Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(Unsafe.ReadUnaligned<Vector256<uint>>(ref Unsafe.Add(ref sBase, botOff + xOff)), 24).AsInt32());

                    Vector256<float> nx = Avx.Multiply(vGrad, Avx.Subtract(aR, aL));
                    Vector256<float> ny = Avx.Multiply(vGrad, Avx.Subtract(aB, aT));

                    // lenSq = nx*nx + ny*ny + 1; 1 步 Newton-Raphson 反平方根達完整單精度準確度
                    Vector256<float> lenSq = Avx.Add(Avx.Add(Avx.Multiply(nx, nx), Avx.Multiply(ny, ny)), vOne);
                    Vector256<float> inv = Avx.ReciprocalSqrt(lenSq);
                    inv = Avx.Multiply(inv, Avx.Subtract(vOneHalf, Avx.Multiply(Avx.Multiply(vHalf, lenSq), Avx.Multiply(inv, inv))));

                    Vector256<float> dot = Avx.Add(Avx.Add(Avx.Multiply(nx, vLx), Avx.Multiply(ny, vLy)), vLz);
                    Vector256<float> ndl = Avx.Max(vZero, Avx.Multiply(dot, inv));

                    Vector256<int> r = Avx.ConvertToVector256Int32(Avx.Max(vZero, Avx.Min(v255, Avx.Multiply(ndl, vR))));
                    Vector256<int> g = Avx.ConvertToVector256Int32(Avx.Max(vZero, Avx.Min(v255, Avx.Multiply(ndl, vG))));
                    Vector256<int> b = Avx.ConvertToVector256Int32(Avx.Max(vZero, Avx.Min(v255, Avx.Multiply(ndl, vB))));

                    Vector256<int> packed = Avx2.Or(Avx2.Or(r, Avx2.ShiftLeftLogical(g, 8)), Avx2.Or(Avx2.ShiftLeftLogical(b, 16), vAlpha));
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, xOff), packed);
                }
            }

            if (paramsBounded && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && intEnd - x >= 4)
            {
                x = ProcessDistantDiffuseVector128Core(
                    ref sBase, ref dRow, rowOff, topOff, botOff, x, intEnd, gradScale, l, rScale, gScale, bScale);
            }

            for (; x < w; x++)
                ComputeDistantDiffuseScalarPixel(ref sBase, ref dRow, rowOff, topOff, botOff, w, x, gradScale, l, rScale, gScale, bScale);
        }

        /// <summary>跨平台 4-px <see cref="Vector128{T}"/> 平行光漫射列核心（供測試與基準量測呼叫）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void ProcessDistantDiffuseRowVector128(
            byte[] s, byte[] dst, int w, int h, int y,
            float gradScale, Point3F l, float rScale, float gScale, float bScale)
        {
            if (w <= 0 || h <= 0)
                return;
            int stride = w * 4;
            int rowOff = y * stride;
            int topOff = Math.Max(0, y - 1) * stride;
            int botOff = Math.Min(h - 1, y + 1) * stride;

            ref byte sBase = ref MemoryMarshal.GetArrayDataReference(s);
            ref byte dRow = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dst), rowOff);

            ComputeDistantDiffuseScalarPixel(ref sBase, ref dRow, rowOff, topOff, botOff, w, 0, gradScale, l, rScale, gScale, bScale);

            int x = 1;
            int intEnd = w - 1;
            bool paramsBounded = float.IsFinite(gradScale) && MathF.Abs(gradScale) <= 1e15f
                && float.IsFinite(l.X) && MathF.Abs(l.X) <= 1e15f
                && float.IsFinite(l.Y) && MathF.Abs(l.Y) <= 1e15f
                && float.IsFinite(l.Z) && MathF.Abs(l.Z) <= 1e15f
                && float.IsFinite(rScale) && MathF.Abs(rScale) <= 1e30f
                && float.IsFinite(gScale) && MathF.Abs(gScale) <= 1e30f
                && float.IsFinite(bScale) && MathF.Abs(bScale) <= 1e30f;

            if (paramsBounded && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && intEnd - x >= 4)
            {
                x = ProcessDistantDiffuseVector128Core(
                    ref sBase, ref dRow, rowOff, topOff, botOff, x, intEnd, gradScale, l, rScale, gScale, bScale);
            }

            for (; x < w; x++)
                ComputeDistantDiffuseScalarPixel(ref sBase, ref dRow, rowOff, topOff, botOff, w, x, gradScale, l, rScale, gScale, bScale);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ProcessDistantDiffuseVector128Core(
            ref byte sBase, ref byte dRow, int rowOff, int topOff, int botOff, int x, int intEnd,
            float gradScale, Point3F l, float rScale, float gScale, float bScale)
        {
            Vector128<float> vGrad = Vector128.Create(gradScale);
            Vector128<float> vLx = Vector128.Create(l.X);
            Vector128<float> vLy = Vector128.Create(l.Y);
            Vector128<float> vLz = Vector128.Create(l.Z);
            Vector128<float> vOne = Vector128.Create(1f);
            Vector128<float> vZero = Vector128<float>.Zero;
            Vector128<float> v255 = Vector128.Create(255f);
            Vector128<float> vR = Vector128.Create(rScale);
            Vector128<float> vG = Vector128.Create(gScale);
            Vector128<float> vB = Vector128.Create(bScale);
            Vector128<uint> vAlpha = Vector128.Create(0xFF000000u);

            int limit4 = intEnd - 4;
            for (; x <= limit4; x += 4)
            {
                int xOff = x * 4;
                Vector128<float> aL = Vector128.ConvertToSingle((Vector128.LoadUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref sBase, rowOff + xOff - 4))) >>> 24).AsInt32());
                Vector128<float> aR = Vector128.ConvertToSingle((Vector128.LoadUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref sBase, rowOff + xOff + 4))) >>> 24).AsInt32());
                Vector128<float> aT = Vector128.ConvertToSingle((Vector128.LoadUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref sBase, topOff + xOff))) >>> 24).AsInt32());
                Vector128<float> aB = Vector128.ConvertToSingle((Vector128.LoadUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref sBase, botOff + xOff))) >>> 24).AsInt32());

                Vector128<float> nx = vGrad * (aR - aL);
                Vector128<float> ny = vGrad * (aB - aT);
                Vector128<float> lenSq = Vector128.MultiplyAddEstimate(ny, ny, Vector128.MultiplyAddEstimate(nx, nx, vOne));
                Vector128<float> inv = vOne / Vector128.Sqrt(lenSq);
                Vector128<float> dot = Vector128.MultiplyAddEstimate(ny, vLy, Vector128.MultiplyAddEstimate(nx, vLx, vLz));
                Vector128<float> ndl = Vector128.MaxNative(vZero, dot * inv);

                Vector128<uint> r = Vector128.ConvertToInt32(Vector128.Round(Vector128.MinNative(v255, Vector128.MaxNative(vZero, ndl * vR)))).AsUInt32();
                Vector128<uint> g = Vector128.ConvertToInt32(Vector128.Round(Vector128.MinNative(v255, Vector128.MaxNative(vZero, ndl * vG)))).AsUInt32();
                Vector128<uint> b = Vector128.ConvertToInt32(Vector128.Round(Vector128.MinNative(v255, Vector128.MaxNative(vZero, ndl * vB)))).AsUInt32();

                Vector128<uint> packed = r | (g << 8) | (b << 16) | vAlpha;
                packed.StoreUnsafe(ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dRow, xOff)));
            }
            return x;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ComputeDistantDiffuseScalarPixel(
            ref byte sBase, ref byte dRow, int rowOff, int topOff, int botOff, int w, int x,
            float gradScale, Point3F l, float rScale, float gScale, float bScale)
        {
            int xL = x > 0 ? x - 1 : 0;
            int xR = x + 1 < w ? x + 1 : w - 1;
            float aL = Unsafe.Add(ref sBase, rowOff + (xL * 4) + 3);
            float aR = Unsafe.Add(ref sBase, rowOff + (xR * 4) + 3);
            float aT = Unsafe.Add(ref sBase, topOff + (x * 4) + 3);
            float aB = Unsafe.Add(ref sBase, botOff + (x * 4) + 3);

            float nx = gradScale * (aR - aL);
            float ny = gradScale * (aB - aT);
            float invLen = 1f / MathF.Sqrt((nx * nx) + (ny * ny) + 1f);
            float ndl = MathF.Max(0f, ((nx * l.X) + (ny * l.Y) + l.Z) * invLen);

            int di = x * 4;
            Unsafe.Add(ref dRow, di) = (byte)Math.Clamp(MathF.Round(ndl * rScale), 0f, 255f);
            Unsafe.Add(ref dRow, di + 1) = (byte)Math.Clamp(MathF.Round(ndl * gScale), 0f, 255f);
            Unsafe.Add(ref dRow, di + 2) = (byte)Math.Clamp(MathF.Round(ndl * bScale), 0f, 255f);
            Unsafe.Add(ref dRow, di + 3) = 255;
        }

        private void ProcessGeneralLightingRow(
            byte[] s, byte[] dst, int w, int h, int y,
            float lr, float lg, float lb, float cosCutoff, Point3F spotDir, Point3F distantDir)
        {
            for (int x = 0; x < w; x++)
            {
                float aL = SampleAlpha(s, w, h, x - 1, y);
                float aR = SampleAlpha(s, w, h, x + 1, y);
                float aT = SampleAlpha(s, w, h, x, y - 1);
                float aB = SampleAlpha(s, w, h, x, y + 1);
                float aC = SampleAlpha(s, w, h, x, y);

                float nx = -surfaceScale * (aR - aL) * 0.5f;
                float ny = -surfaceScale * (aB - aT) * 0.5f;
                Point3F n = Normalize(new Point3F(nx, ny, 1f));
                Point3F pt = new(x, y, aC * surfaceScale);

                Point3F l = kind == LightKind.Distant
                    ? distantDir
                    : Normalize(new Point3F(location.X - pt.X, location.Y - pt.Y, location.Z - pt.Z));

                float atten = 1f;
                if (kind == LightKind.Spot)
                {
                    float dotSpot = (-l.X * spotDir.X) + (-l.Y * spotDir.Y) + (-l.Z * spotDir.Z);
                    atten = dotSpot >= cosCutoff ? MathF.Pow(MathF.Max(0f, dotSpot), MathF.Max(0f, spotExp)) : 0f;
                }

                float intensity;
                if (isDiffuse)
                {
                    float ndl = MathF.Max(0f, (n.X * l.X) + (n.Y * l.Y) + (n.Z * l.Z));
                    intensity = kFactor * ndl * atten;
                }
                else
                {
                    Point3F hVec = Normalize(new Point3F(l.X, l.Y, l.Z + 1f));
                    float ndh = MathF.Max(0f, (n.X * hVec.X) + (n.Y * hVec.Y) + (n.Z * hVec.Z));
                    intensity = kFactor * MathF.Pow(ndh, MathF.Max(0f, shininess)) * atten;
                }

                int di = ((y * w) + x) * 4;
                dst[di] = (byte)Math.Clamp(MathF.Round(lr * intensity * 255f), 0f, 255f);
                dst[di + 1] = (byte)Math.Clamp(MathF.Round(lg * intensity * 255f), 0f, 255f);
                dst[di + 2] = (byte)Math.Clamp(MathF.Round(lb * intensity * 255f), 0f, 255f);
                dst[di + 3] = isDiffuse ? (byte)255 : (byte)Math.Clamp(MathF.Round(MathF.Max(lr, MathF.Max(lg, lb)) * intensity * 255f), 0f, 255f);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float SampleAlpha(byte[] s, int w, int h, int x, int y) =>
            s[((Math.Clamp(y, 0, h - 1) * w) + Math.Clamp(x, 0, w - 1)) * 4 + 3] / 255f;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Point3F Normalize(Point3F v)
        {
            float len = MathF.Sqrt((v.X * v.X) + (v.Y * v.Y) + (v.Z * v.Z));
            return len > 1e-6f ? new Point3F(v.X / len, v.Y / len, v.Z / len) : new Point3F(0f, 0f, 1f);
        }
    }
}
