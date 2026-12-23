using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Morion.Graphics;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Showcase;

internal static class ShowcaseArtwork
{
    public readonly record struct CodecRoundTripEntry(string Label, RgbaImage Image, int EncodedBytes);

    public static RgbaImage CreateAlpineAuroraArtwork(int width, int height)
    {
        using var surface = GraphicsSurface.CreateSoftware(width, height);
        using (FrameCanvas c = surface.BeginFrame())
        {
            c.FillLinearGradient(
                new RectF(0f, 0f, width, height * 0.58f),
                90f,
                0f,
                new GradientStop(0f, Color.Rgb(10, 22, 54)),
                new GradientStop(0.55f, Color.Rgb(24, 90, 145)),
                new GradientStop(1f, Color.Rgb(255, 138, 92)));

            // Aurora glow bands & setting sun
            c.FillRadialGradient(
                new RectF(width * 0.05f, height * 0.02f, width * 0.9f, height * 0.45f),
                new PointF(0.68f, 0.78f),
                0.70f,
                0f,
                new GradientStop(0f, Color.Rgba(255, 225, 140, 240)),
                new GradientStop(0.35f, Color.Rgba(255, 130, 100, 145)),
                new GradientStop(1f, Color.Rgba(60, 210, 180, 0)));

            c.FillEllipse(
                new RectF((width * 0.68f) - 18f, (height * 0.28f) - 18f, 36f, 36f),
                Color.Rgba(255, 242, 195, 245));

            // Aurora emerald ribbon across upper sky
            c.DrawSvgPath(
                "M 0 38 Q 75 6 140 28 T 280 22",
                new RectF(0f, 4f, width, height * 0.25f),
                280f,
                60f,
                Color.Rgba(80, 255, 195, 135),
                strokeWidth: 4.5f);

            // Far mountain range
            c.FillPolygon(
                Color.Rgb(42, 48, 86),
                new PointF(0f, height * 0.60f),
                new PointF(width * 0.16f, height * 0.36f),
                new PointF(width * 0.34f, height * 0.50f),
                new PointF(width * 0.56f, height * 0.30f),
                new PointF(width * 0.78f, height * 0.48f),
                new PointF(width * 0.94f, height * 0.34f),
                new PointF(width, height * 0.42f),
                new PointF(width, height * 0.60f));

            // Near ridge
            c.FillPolygon(
                Color.Rgb(20, 26, 48),
                new PointF(0f, height * 0.60f),
                new PointF(width * 0.10f, height * 0.44f),
                new PointF(width * 0.28f, height * 0.56f),
                new PointF(width * 0.48f, height * 0.40f),
                new PointF(width * 0.68f, height * 0.55f),
                new PointF(width * 0.88f, height * 0.45f),
                new PointF(width, height * 0.58f));

            // Alpine lake mirror
            c.FillLinearGradient(
                new RectF(0f, height * 0.57f, width, height * 0.43f),
                90f,
                0f,
                new GradientStop(0f, Color.Rgb(34, 72, 118)),
                new GradientStop(0.55f, Color.Rgb(18, 46, 86)),
                new GradientStop(1f, Color.Rgb(8, 22, 46)));

            // Sun reflection shimmer on water
            for (int row = 0; row < 6; row++)
            {
                float y = (height * 0.62f) + (row * (height * 0.055f));
                float wBar = 52f - (row * 5f);
                c.FillRoundRect(
                    new RectF((width * 0.68f) - (wBar * 0.5f), y, wBar, 3.2f),
                    1.5f,
                    Color.Rgba(255, 200, 130, (byte)(210 - (row * 26))));
            }
        }

        byte[] px = new byte[width * height * 4];
        surface.TryCopyRgba(px);
        return new RgbaImage(width, height, px, hasNonOpaqueAlpha: false);
    }

    public static RgbaImage CreateNeonCityArtwork(int width, int height)
    {
        using var surface = GraphicsSurface.CreateSoftware(width, height);
        using (FrameCanvas c = surface.BeginFrame())
        {
            c.FillLinearGradient(
                new RectF(0f, 0f, width, height * 0.72f),
                90f,
                0f,
                new GradientStop(0f, Color.Rgb(18, 12, 44)),
                new GradientStop(0.6f, Color.Rgb(72, 24, 92)),
                new GradientStop(1f, Color.Rgb(236, 72, 118)));

            // Neon moon disc
            c.FillRadialGradient(
                new RectF(width * 0.25f, height * 0.04f, width * 0.50f, width * 0.50f),
                new PointF(0.5f, 0.5f),
                0.72f,
                0f,
                new GradientStop(0f, Color.Rgba(255, 236, 170, 255)),
                new GradientStop(0.45f, Color.Rgba(255, 110, 145, 200)),
                new GradientStop(1f, Color.Rgba(180, 40, 120, 0)));

            c.FillEllipse(
                new RectF((width * 0.5f) - 24f, (height * 0.28f) - 24f, 48f, 48f),
                Color.Rgba(255, 224, 155, 245));

            // Skyline towers with lit windows
            ReadOnlySpan<(float x, float w, float h)> towers =
            [
                (0.02f, 0.11f, 0.34f), (0.14f, 0.09f, 0.46f), (0.24f, 0.13f, 0.38f),
                (0.39f, 0.10f, 0.52f), (0.51f, 0.12f, 0.42f), (0.65f, 0.10f, 0.49f),
                (0.77f, 0.11f, 0.36f), (0.89f, 0.10f, 0.44f)
            ];

            float horizonY = height * 0.70f;
            for (int t = 0; t < towers.Length; t++)
            {
                float bx = towers[t].x * width;
                float bw = towers[t].w * width;
                float bh = towers[t].h * height;
                float by = horizonY - bh;
                c.FillRect(new RectF(bx, by, bw, bh), Color.Rgb(16, 18, 36));
                c.StrokeRect(new RectF(bx, by, bw, bh), new Stroke(Color.Rgba(80, 220, 255, 95), 1f));

                for (float wy = by + 7f; wy < horizonY - 8f; wy += 9f)
                {
                    for (float wx = bx + 5f; wx < bx + bw - 6f; wx += 7f)
                    {
                        bool cyan = ((int)(wx + wy + t)) % 3 == 0;
                        Color win = cyan ? Color.Rgb(72, 235, 255) : Color.Rgb(255, 200, 95);
                        c.FillRect(new RectF(wx, wy, 3.5f, 4.5f), win);
                    }
                }
            }

            // Neon harbor reflection
            c.FillLinearGradient(
                new RectF(0f, horizonY, width, height - horizonY),
                90f,
                0f,
                new GradientStop(0f, Color.Rgb(42, 20, 68)),
                new GradientStop(1f, Color.Rgb(10, 14, 34)));

            for (int s = 0; s < 5; s++)
            {
                float ry = horizonY + 8f + (s * 9f);
                c.FillRoundRect(
                    new RectF((width * 0.22f) + (s * 12f), ry, width * (0.56f - (s * 0.06f)), 2.5f),
                    1f,
                    Color.Rgba(90, 235, 255, (byte)(180 - (s * 28))));
            }
        }

        byte[] px = new byte[width * height * 4];
        surface.TryCopyRgba(px);
        return new RgbaImage(width, height, px, hasNonOpaqueAlpha: false);
    }

    public static List<CodecRoundTripEntry> RunCodecRoundTrips(RgbaImage source)
    {
        var list = new List<CodecRoundTripEntry>(6);

        var pngWriter = new ArrayBufferWriter<byte>(16384);
        ImageCodec.EncodePng(source.Pixels, source.Width, source.Height, pngWriter);
        ImageCodec.TryDecode(pngWriter.WrittenSpan, out RgbaImage? pngImg, out _);
        list.Add(new CodecRoundTripEntry($"PNG {pngWriter.WrittenCount / 1024}KB", pngImg ?? source, pngWriter.WrittenCount));

        byte[] jpgBytes = ImageCodec.EncodeJpeg(source.Pixels, source.Width, source.Height, 92);
        ImageCodec.TryDecode(jpgBytes, out RgbaImage? jpgImg, out _);
        list.Add(new CodecRoundTripEntry($"JPEG {jpgBytes.Length / 1024}KB", jpgImg ?? source, jpgBytes.Length));

        byte[] bmpBytes = EncodeBmp24(source);
        ImageCodec.TryDecode(bmpBytes, out RgbaImage? bmpImg, out _);
        list.Add(new CodecRoundTripEntry($"BMP {bmpBytes.Length / 1024}KB", bmpImg ?? source, bmpBytes.Length));

        byte[] gifBytes = CreateQuantizedGif2x2PaletteTile();
        ImageCodec.TryDecode(gifBytes, out RgbaImage? gifImg, out _);
        list.Add(new CodecRoundTripEntry($"GIF87A {gifBytes.Length}B", gifImg ?? source, gifBytes.Length));

        byte[] webpBytes = CreateLosslessVp8LBadge();
        ImageCodec.TryDecode(webpBytes, out RgbaImage? webpImg, out _);
        list.Add(new CodecRoundTripEntry($"WEBP {webpBytes.Length}B", webpImg ?? source, webpBytes.Length));

        RgbaImage small = ImageResizer.ResizeBilinear(source, Math.Max(8, source.Width / 4), Math.Max(8, source.Height / 4));
        RgbaImage upscaled = ImageResizer.ResizeBilinear(small, source.Width, source.Height);
        list.Add(new CodecRoundTripEntry($"BILINEAR {source.Width}X{source.Height}", upscaled, upscaled.RgbaPixels.Length));

        return list;
    }

    public static long MeasureSteadyStateCommandBufferBytes()
    {
        using var buffer = new CommandBuffer(32);
        ReadOnlySpan<PointF> poly = [new(0f, 0f), new(18f, 4f), new(10f, 20f)];

        for (int warm = 0; warm < 2; warm++)
        {
            buffer.Reset();
            using FrameCanvas c = new(buffer);
            c.FillRoundRect(new RectF(2f, 2f, 24f, 16f), 4f, Color.Rgb(64, 160, 255));
            c.FillPolygon(Color.White, poly);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            buffer.Reset();
            using FrameCanvas c = new(buffer);
            c.FillRoundRect(new RectF(2f, 2f, 24f, 16f), 4f, Color.Rgb(64, 160, 255));
            c.FillPolygon(Color.White, poly);
        }
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    public static bool VerifyXxeProtection()
    {
        byte[] unsafeSvg = Encoding.UTF8.GetBytes("<!DOCTYPE svg [<!ENTITY xxe SYSTEM \"file:///secret\">]><svg>&xxe;</svg>");
        return !SvgInspector.TryParseMetadata(unsafeSvg, out _);
    }

    private static byte[] EncodeBmp24(RgbaImage img)
    {
        int stride = ((img.Width * 3) + 3) & ~3;
        int pixelBytes = stride * img.Height;
        byte[] bmp = new byte[54 + pixelBytes];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), img.Width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), img.Height);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 24);

        byte[] px = img.RgbaPixels;
        for (int y = 0; y < img.Height; y++)
        {
            int srcRow = (img.Height - 1 - y) * img.Width * 4;
            int dstRow = 54 + (y * stride);
            for (int x = 0; x < img.Width; x++)
            {
                int si = srcRow + (x * 4);
                int di = dstRow + (x * 3);
                bmp[di] = px[si + 2];
                bmp[di + 1] = px[si + 1];
                bmp[di + 2] = px[si];
            }
        }
        return bmp;
    }

    private static byte[] CreateQuantizedGif2x2PaletteTile()
    {
        byte[] bits = [];
        int acc = 0, n = 0;
        void Emit(int val, int w)
        {
            for (int i = 0; i < w; i++)
            {
                acc |= ((val >> i) & 1) << n++;
                if (n == 8)
                {
                    Array.Resize(ref bits, bits.Length + 1);
                    bits[^1] = (byte)acc;
                    acc = 0;
                    n = 0;
                }
            }
        }

        Emit(4, 3); // Clear
        Emit(0, 3);
        Emit(1, 3);
        Emit(2, 3);
        Emit(3, 4); // table hit 8 entries -> 4-bit codes
        Emit(5, 4); // EOI
        if (n > 0)
        {
            Array.Resize(ref bits, bits.Length + 1);
            bits[^1] = (byte)acc;
        }

        using var ms = new MemoryStream();
        ms.Write("GIF87a"u8);
        ms.Write([0x02, 0x00, 0x02, 0x00, 0x81, 0x00, 0x00]); // 2x2, 4-entry GCT
        ms.Write([255, 86, 120, 64, 210, 255, 90, 245, 175, 255, 215, 70]);
        ms.Write([0x2C, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x02, 0x00, 0x00]);
        ms.WriteByte(2);
        ms.WriteByte((byte)bits.Length);
        ms.Write(bits);
        ms.WriteByte(0x00);
        ms.WriteByte(0x3B);
        return ms.ToArray();
    }

    private static byte[] CreateLosslessVp8LBadge()
    {
        var bytes = new List<byte>();
        int acc = 0, n = 0;
        void Emit(int val, int w)
        {
            for (int i = 0; i < w; i++)
            {
                acc |= ((val >> i) & 1) << n++;
                if (n == 8) { bytes.Add((byte)acc); acc = 0; n = 0; }
            }
        }

        Emit(31, 14); // 32x32
        Emit(31, 14);
        Emit(1, 1);
        Emit(0, 3);
        Emit(0, 1);
        Emit(0, 1);
        Emit(0, 1);
        ReadOnlySpan<int> syms = [215, 45, 240, 235, 0]; // ARGB(235, 45, 215, 240)
        foreach (int sym in syms)
        {
            Emit(1, 1);
            Emit(0, 1);
            Emit(1, 1);
            Emit(sym, 8);
        }
        if (n > 0) bytes.Add((byte)acc);

        byte[] vp8l = [0x2F, .. bytes];
        int pad = vp8l.Length & 1;
        int riffPayload = 4 + 8 + vp8l.Length + pad;
        byte[] webp = new byte[8 + riffPayload];
        "RIFF"u8.CopyTo(webp.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(webp.AsSpan(4, 4), (uint)riffPayload);
        "WEBP"u8.CopyTo(webp.AsSpan(8, 4));
        "VP8L"u8.CopyTo(webp.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(webp.AsSpan(16, 4), (uint)vp8l.Length);
        vp8l.CopyTo(webp, 20);
        return webp;
    }
}
