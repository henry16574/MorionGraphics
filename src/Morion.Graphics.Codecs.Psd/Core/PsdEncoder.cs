using Morion.Graphics.Imaging;
using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Morion.Graphics.ColorManagement;

namespace Morion.Graphics.Codecs.Psd;

internal static class PsdEncoder
{
    public static byte[] EncodePixmap(
        ReadOnlySpan<byte> sourcePixels,
        in PixmapInfo sourceInfo,
        int sourceRowBytes,
        in PsdEncodeOptions options)
    {
        if (!SoftwareCodecSpanFallback.TryValidateSource(sourcePixels, in sourceInfo, sourceRowBytes, out int srcStride, out string? err))
            throw new ArgumentException(err);

        int w = sourceInfo.Width, h = sourceInfo.Height;
        int maxDim = options.IsPsb ? 300_000 : 30_000;
        if (w > maxDim || h > maxDim)
            throw new ArgumentOutOfRangeException(nameof(sourceInfo), $"Dimensions {w}x{h} exceed {(options.IsPsb ? "PSB" : "PSD")} limit ({maxDim}).");

        SelectEncodingLayout(in sourceInfo, out int depth, out PsdColorMode mode, out int channels, out PixelFormat workFmt);
        PsdCompression comp = ResolveCompression(options.Compression, depth);
        PsdCompression mergedComp = ResolveMergedCompression(options.Compression, depth, w, options.IsPsb);

        int workRowBytes = checked(w * new PixmapInfo(w, 1, workFmt).BytesPerPixel);
        int workTotal = checked(workRowBytes * h);
        int planeRowBytes = PsdChannelCompression.GetScanlineByteLength(w, depth);
        int planeSize = checked(planeRowBytes * h);
        int allPlanarSize = checked(planeSize * channels);

        byte[] workRent = ArrayPool<byte>.Shared.Rent(workTotal);
        byte[]? planarRent = null;
        try
        {
            planarRent = ArrayPool<byte>.Shared.Rent(allPlanarSize);
            if (sourceInfo.Format == PixelFormat.Alpha8)
            {
                // Encode Alpha8 as 2-channel Grayscale+Alpha (gray=255, alpha=value) so alpha is preserved losslessly.
                Span<byte> planar = planarRent.AsSpan(0, allPlanarSize);
                planar[..planeSize].Fill(255);
                Span<byte> aPlane = planar.Slice(planeSize, planeSize);
                for (int y = 0; y < h; y++)
                    sourcePixels.Slice(y * srcStride, w).CopyTo(aPlane.Slice(y * planeRowBytes, w));
            }
            else
            {
                var workInfo = new PixmapInfo(w, h, workFmt, channels is 2 or 4 ? AlphaType.Unpremultiplied : AlphaType.Opaque, sourceInfo.ColorSpace);
                PixelConverter.Convert(sourcePixels, in sourceInfo, workRent.AsSpan(0, workTotal), in workInfo, srcStride, workRowBytes);
                DeinterleaveToPlanar(workRent.AsSpan(0, workTotal), w, h, depth, channels, planarRent.AsSpan(0, allPlanarSize), planeSize);
            }

            using var ms = new MemoryStream(Math.Max(256, allPlanarSize / 2));
            WriteFileHeader(ms, options.IsPsb, channels, w, h, depth, mode);
            WriteUInt32BE(ms, 0); // Color Mode Data Length = 0
            WriteImageResources(ms, sourceInfo.EffectiveColorSpace, in options);
            if (options.IsPsb) WriteUInt64BE(ms, 0); else WriteUInt32BE(ms, 0); // Layer & Mask Length = 0
            WriteMergedSection(ms, options.IsPsb, mergedComp, planarRent.AsSpan(0, allPlanarSize), channels, w, h, depth);
            _ = comp;
            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(workRent);
            if (planarRent is not null) ArrayPool<byte>.Shared.Return(planarRent);
        }
    }

    public static byte[] EncodeLayered(
        int canvasWidth,
        int canvasHeight,
        ReadOnlySpan<PsdLayerInput> layers,
        in PsdEncodeOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(canvasWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(canvasHeight, 0);
        int maxDim = options.IsPsb ? 300_000 : 30_000;
        if (canvasWidth > maxDim || canvasHeight > maxDim)
            throw new ArgumentOutOfRangeException(nameof(canvasWidth), $"Canvas dimensions {canvasWidth}x{canvasHeight} exceed {(options.IsPsb ? "PSB" : "PSD")} limit ({maxDim}).");
        if (layers.Length > short.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(layers), $"Layer count {layers.Length} exceeds maximum ({short.MaxValue}).");

        int maxDepth = 8;
        ColorSpace docCs = ColorSpace.Srgb;
        for (int i = 0; i < layers.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(layers[i].Pixmap);
            PixelFormat lf = layers[i].Pixmap.Info.Format;
            if (lf is PixelFormat.RgbaF32 or PixelFormat.RgbaF16) maxDepth = 32;
            else if (maxDepth < 16 && lf is PixelFormat.Rgba16161616 or PixelFormat.Rgb161616 or PixelFormat.Gray16 or PixelFormat.Rgba1010102) maxDepth = 16;
            if (i == 0) docCs = layers[i].Pixmap.Info.EffectiveColorSpace;
        }

        PsdCompression comp = ResolveCompression(options.Compression, maxDepth);
        PixelFormat layerWorkFmt = maxDepth == 32 ? PixelFormat.RgbaF32 : maxDepth == 16 ? PixelFormat.Rgba16161616 : PixelFormat.Rgba8888;

        // 1. 編碼每個圖層之 4 個平面通道 (-1=Alpha, 0=R, 1=G, 2=B) 並同時合成預覽畫布
        int canvasF32Bytes = checked(canvasWidth * canvasHeight * 16);
        byte[] canvasF32 = new byte[canvasF32Bytes];
        var encodedLayerChannels = new byte[layers.Length][][];

        for (int i = 0; i < layers.Length; i++)
        {
            PsdLayerInput li = layers[i];
            int lw = li.Pixmap.Width, lh = li.Pixmap.Height;
            var chPayloads = new byte[4][]; // [-1, 0, 1, 2]

            int workBpp = maxDepth == 32 ? 16 : maxDepth == 16 ? 8 : 4;
            int workLen = checked(lw * lh * workBpp);
            int planeSize = checked(PsdChannelCompression.GetScanlineByteLength(lw, maxDepth) * lh);
            byte[] workRent = ArrayPool<byte>.Shared.Rent(workLen);
            byte[]? planarRent = null;
            try
            {
                planarRent = ArrayPool<byte>.Shared.Rent(planeSize * 4);
                var dstWorkInfo = new PixmapInfo(lw, lh, layerWorkFmt, AlphaType.Unpremultiplied, docCs);
                PixelConverter.Convert(li.Pixmap.Span, li.Pixmap.Info, workRent.AsSpan(0, workLen), in dstWorkInfo, li.Pixmap.RowBytes, lw * workBpp);
                DeinterleaveToPlanar(workRent.AsSpan(0, workLen), lw, lh, maxDepth, 4, planarRent.AsSpan(0, planeSize * 4), planeSize);

                // DeinterleaveToPlanar 順序為 R(0), G(1), B(2), A(3)；Layer Channels 寫入順序為 A(-1), R(0), G(1), B(2)
                chPayloads[0] = EncodeSingleLayerChannel(planarRent.AsSpan(planeSize * 3, planeSize), lw, lh, maxDepth, comp, options.IsPsb);
                chPayloads[1] = EncodeSingleLayerChannel(planarRent.AsSpan(0, planeSize), lw, lh, maxDepth, comp, options.IsPsb);
                chPayloads[2] = EncodeSingleLayerChannel(planarRent.AsSpan(planeSize, planeSize), lw, lh, maxDepth, comp, options.IsPsb);
                chPayloads[3] = EncodeSingleLayerChannel(planarRent.AsSpan(planeSize * 2, planeSize), lw, lh, maxDepth, comp, options.IsPsb);
                encodedLayerChannels[i] = chPayloads;

                if (li.IsVisible && li.Opacity > 0)
                {
                    CompositeLayerIntoF32Canvas(li, docCs, canvasF32, canvasWidth, canvasHeight);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(workRent);
                if (planarRent is not null) ArrayPool<byte>.Shared.Return(planarRent);
            }
        }

        // 2. 組裝 Layer Info 區塊
        byte[] layerInfoPayload = BuildLayerInfoBlock(layers, encodedLayerChannels, options.IsPsb);

        // 3. 寫入完整 PSD / PSB 檔案並附上合成相容預覽圖
        using var ms = new MemoryStream();
        WriteFileHeader(ms, options.IsPsb, channels: 4, canvasWidth, canvasHeight, maxDepth, PsdColorMode.Rgb);
        WriteUInt32BE(ms, 0);
        WriteImageResources(ms, docCs, in options);

        using (var lmStream = new MemoryStream())
        {
            if (layers.Length == 0)
            {
                if (options.IsPsb) WriteUInt64BE(lmStream, 0); else WriteUInt32BE(lmStream, 0);
            }
            else if (maxDepth == 8)
            {
                if (options.IsPsb) WriteUInt64BE(lmStream, (ulong)layerInfoPayload.Length);
                else WriteUInt32BE(lmStream, (uint)layerInfoPayload.Length);
                lmStream.Write(layerInfoPayload);
                WriteUInt32BE(lmStream, 0); // Global layer mask info = 0
            }
            else
            {
                // 16-bit / 32-bit Photoshop 規範：主 LayerInfo 長度為 0，圖層置於 Lr16 / Lr32 全域標籤區塊
                if (options.IsPsb) WriteUInt64BE(lmStream, 0); else WriteUInt32BE(lmStream, 0);
                WriteUInt32BE(lmStream, 0); // Global layer mask info = 0
                lmStream.Write("8BIM"u8);
                lmStream.Write(maxDepth == 16 ? "Lr16"u8 : "Lr32"u8);
                if (options.IsPsb) WriteUInt64BE(lmStream, (ulong)layerInfoPayload.Length);
                else WriteUInt32BE(lmStream, (uint)layerInfoPayload.Length);
                lmStream.Write(layerInfoPayload);
            }

            if ((lmStream.Length & 1) != 0) lmStream.WriteByte(0);
            byte[] lmBytes = lmStream.ToArray();
            if (options.IsPsb) WriteUInt64BE(ms, (ulong)lmBytes.Length);
            else WriteUInt32BE(ms, (uint)lmBytes.Length);
            ms.Write(lmBytes);
        }

        // 4. 將合成之 canvasF32 轉為 maxDepth 平面並寫入 Merged Image Data
        int mergedWorkBpp = maxDepth == 32 ? 16 : maxDepth == 16 ? 8 : 4;
        int mergedWorkLen = checked(canvasWidth * canvasHeight * mergedWorkBpp);
        int mergedPlaneLen = checked(PsdChannelCompression.GetScanlineByteLength(canvasWidth, maxDepth) * canvasHeight);
        PsdCompression mergedComp = ResolveMergedCompression(options.Compression, maxDepth, canvasWidth, options.IsPsb);
        byte[] mWork = ArrayPool<byte>.Shared.Rent(mergedWorkLen);
        byte[]? mPlanar = null;
        try
        {
            mPlanar = ArrayPool<byte>.Shared.Rent(mergedPlaneLen * 4);
            var cSrcInfo = new PixmapInfo(canvasWidth, canvasHeight, PixelFormat.RgbaF32, AlphaType.Unpremultiplied, docCs);
            var cDstInfo = new PixmapInfo(canvasWidth, canvasHeight, layerWorkFmt, AlphaType.Unpremultiplied, docCs);
            PixelConverter.Convert(canvasF32, in cSrcInfo, mWork.AsSpan(0, mergedWorkLen), in cDstInfo, canvasWidth * 16, canvasWidth * mergedWorkBpp);
            DeinterleaveToPlanar(mWork.AsSpan(0, mergedWorkLen), canvasWidth, canvasHeight, maxDepth, 4, mPlanar.AsSpan(0, mergedPlaneLen * 4), mergedPlaneLen);
            WriteMergedSection(ms, options.IsPsb, mergedComp, mPlanar.AsSpan(0, mergedPlaneLen * 4), 4, canvasWidth, canvasHeight, maxDepth);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(mWork);
            if (mPlanar is not null) ArrayPool<byte>.Shared.Return(mPlanar);
        }

        return ms.ToArray();
    }

    private static void CompositeLayerIntoF32Canvas(in PsdLayerInput li, ColorSpace docCs, Span<byte> canvasF32, int cw, int ch)
    {
        int lw = li.Pixmap.Width, lh = li.Pixmap.Height;
        RectI bounds = new(li.Left, li.Top, lw, lh);
        RectI clip = bounds.Intersect(new RectI(0, 0, cw, ch));
        if (clip.IsEmpty) return;

        int len = checked(lw * lh * 16);
        byte[] f32Rent = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            var dstInfo = new PixmapInfo(lw, lh, PixelFormat.RgbaF32, AlphaType.Unpremultiplied, docCs);
            PixelConverter.Convert(li.Pixmap.Span, li.Pixmap.Info, f32Rent.AsSpan(0, len), in dstInfo, li.Pixmap.RowBytes, lw * 16);
            float op = li.Opacity / 255f;

            for (int cy = clip.Top; cy < clip.Bottom; cy++)
            {
                int ly = cy - li.Top;
                for (int cx = clip.Left; cx < clip.Right; cx++)
                {
                    int lx = cx - li.Left;
                    int si = ((ly * lw) + lx) * 16;
                    float sr = BinaryPrimitives.ReadSingleLittleEndian(f32Rent.AsSpan(si, 4));
                    float sg = BinaryPrimitives.ReadSingleLittleEndian(f32Rent.AsSpan(si + 4, 4));
                    float sb = BinaryPrimitives.ReadSingleLittleEndian(f32Rent.AsSpan(si + 8, 4));
                    float sa = Math.Clamp(BinaryPrimitives.ReadSingleLittleEndian(f32Rent.AsSpan(si + 12, 4)) * op, 0f, 1f);
                    if (sa <= 0f) continue;

                    int di = ((cy * cw) + cx) * 16;
                    float dr = BinaryPrimitives.ReadSingleLittleEndian(canvasF32.Slice(di, 4));
                    float dg = BinaryPrimitives.ReadSingleLittleEndian(canvasF32.Slice(di + 4, 4));
                    float db = BinaryPrimitives.ReadSingleLittleEndian(canvasF32.Slice(di + 8, 4));
                    float da = BinaryPrimitives.ReadSingleLittleEndian(canvasF32.Slice(di + 12, 4));

                    float br = PsdLayerCompositor.ApplyBlendChannel(dr, sr, li.BlendMode);
                    float bg = PsdLayerCompositor.ApplyBlendChannel(dg, sg, li.BlendMode);
                    float bb = PsdLayerCompositor.ApplyBlendChannel(db, sb, li.BlendMode);

                    float outA = sa + (da * (1f - sa));
                    if (outA <= 1e-7f) continue;
                    float mr = ((1f - da) * sr) + (da * br);
                    float mg = ((1f - da) * sg) + (da * bg);
                    float mb = ((1f - da) * sb) + (da * bb);

                    BinaryPrimitives.WriteSingleLittleEndian(canvasF32.Slice(di, 4), ((sa * mr) + (da * (1f - sa) * dr)) / outA);
                    BinaryPrimitives.WriteSingleLittleEndian(canvasF32.Slice(di + 4, 4), ((sa * mg) + (da * (1f - sa) * dg)) / outA);
                    BinaryPrimitives.WriteSingleLittleEndian(canvasF32.Slice(di + 8, 4), ((sa * mb) + (da * (1f - sa) * db)) / outA);
                    BinaryPrimitives.WriteSingleLittleEndian(canvasF32.Slice(di + 12, 4), outA);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(f32Rent);
        }
    }

    private static byte[] BuildLayerInfoBlock(ReadOnlySpan<PsdLayerInput> layers, byte[][][] chPayloads, bool isPsb)
    {
        using var ms = new MemoryStream();
        // 負數圖層數量表示第一個 Alpha 通道對應合併透明度（Photoshop 標準規範）
        WriteInt16BE(ms, (short)(-layers.Length));

        ReadOnlySpan<short> chIds = [-1, 0, 1, 2];
        for (int i = 0; i < layers.Length; i++)
        {
            PsdLayerInput li = layers[i];
            int top = li.Top, left = li.Left;
            int bottom = top + li.Pixmap.Height, right = left + li.Pixmap.Width;
            WriteInt32BE(ms, top);
            WriteInt32BE(ms, left);
            WriteInt32BE(ms, bottom);
            WriteInt32BE(ms, right);
            WriteUInt16BE(ms, 4);

            for (int c = 0; c < 4; c++)
            {
                WriteInt16BE(ms, chIds[c]);
                if (isPsb) WriteUInt64BE(ms, (ulong)chPayloads[i][c].Length);
                else WriteUInt32BE(ms, (uint)chPayloads[i][c].Length);
            }

            ms.Write("8BIM"u8);
            ms.Write(PsdParser.GetBlendModeKeyBytes(li.BlendMode));
            ms.WriteByte(li.Opacity);
            ms.WriteByte(0); // Clipping = base
            ms.WriteByte(li.IsVisible ? (byte)0x08 : (byte)0x0A); // bit 1 = hidden, bit 3 = bit4 valid
            ms.WriteByte(0); // Filler

            byte[] extraBytes = BuildLayerExtraData(li.Name ?? $"Layer {i + 1}");
            WriteUInt32BE(ms, (uint)extraBytes.Length);
            ms.Write(extraBytes);
        }

        for (int i = 0; i < layers.Length; i++)
        {
            for (int c = 0; c < 4; c++)
                ms.Write(chPayloads[i][c]);
        }

        if ((ms.Length & 1) != 0) ms.WriteByte(0);
        return ms.ToArray();
    }

    private static byte[] BuildLayerExtraData(string layerName)
    {
        using var ms = new MemoryStream();
        WriteUInt32BE(ms, 0); // Layer mask data = 0
        WriteUInt32BE(ms, 0); // Blending ranges = 0

        // Pascal string (4-byte aligned, ASCII fallback)
        byte[] utf8 = Encoding.UTF8.GetBytes(layerName);
        int pLen = Math.Min(255, utf8.Length);
        ms.WriteByte((byte)pLen);
        ms.Write(utf8, 0, pLen);
        int totalPascal = 1 + pLen;
        int pad = ((totalPascal + 3) & ~3) - totalPascal;
        for (int k = 0; k < pad; k++) ms.WriteByte(0);

        // Unicode UTF-16BE 'luni' Additional Layer Info block
        byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(layerName);
        int luniLen = 4 + utf16.Length;
        int luniPad = (luniLen & 3) == 0 ? 0 : 4 - (luniLen & 3);
        ms.Write("8BIM"u8);
        ms.Write("luni"u8);
        WriteUInt32BE(ms, (uint)(luniLen + luniPad));
        WriteUInt32BE(ms, (uint)layerName.Length);
        ms.Write(utf16);
        for (int k = 0; k < luniPad; k++) ms.WriteByte(0);

        return ms.ToArray();
    }

    private static byte[] EncodeSingleLayerChannel(ReadOnlySpan<byte> plane, int w, int h, int depth, PsdCompression comp, bool isPsb)
    {
        using var ms = new MemoryStream();
        WriteUInt16BE(ms, (ushort)comp);
        int rowBytes = PsdChannelCompression.GetScanlineByteLength(w, depth);

        if (comp == PsdCompression.Raw)
        {
            ms.Write(plane);
        }
        else if (comp == PsdCompression.RlePackBits)
        {
            var packedRows = new byte[h][];
            byte[] rowScratch = ArrayPool<byte>.Shared.Rent(PsdChannelCompression.PackBitsMaxLength(rowBytes));
            try
            {
                for (int y = 0; y < h; y++)
                {
                    int n = PsdChannelCompression.PackBitsScanline(plane.Slice(y * rowBytes, rowBytes), rowScratch);
                    packedRows[y] = rowScratch.AsSpan(0, n).ToArray();
                    if (isPsb) WriteUInt32BE(ms, (uint)n);
                    else WriteUInt16BE(ms, (ushort)n);
                }
                for (int y = 0; y < h; y++) ms.Write(packedRows[y]);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rowScratch);
            }
        }
        else
        {
            byte[] copy = plane.ToArray();
            if (comp == PsdCompression.ZipPrediction)
                PsdChannelCompression.ApplyHorizontalPrediction(copy, w, h, depth);
            ms.Write(PsdChannelCompression.CompressZlib(copy));
        }

        return ms.ToArray();
    }

    private static void WriteMergedSection(Stream ms, bool isPsb, PsdCompression comp, ReadOnlySpan<byte> allPlanar, int channels, int w, int h, int depth)
    {
        WriteUInt16BE(ms, (ushort)comp);
        int rowBytes = PsdChannelCompression.GetScanlineByteLength(w, depth);
        int planeSize = checked(rowBytes * h);

        if (comp == PsdCompression.Raw)
        {
            ms.Write(allPlanar);
            return;
        }

        if (comp == PsdCompression.RlePackBits)
        {
            int totalRows = checked(channels * h);
            var packedRows = new byte[totalRows][];
            byte[] scratch = ArrayPool<byte>.Shared.Rent(PsdChannelCompression.PackBitsMaxLength(rowBytes));
            try
            {
                for (int r = 0; r < totalRows; r++)
                {
                    int n = PsdChannelCompression.PackBitsScanline(allPlanar.Slice(r * rowBytes, rowBytes), scratch);
                    packedRows[r] = scratch.AsSpan(0, n).ToArray();
                    if (isPsb) WriteUInt32BE(ms, (uint)n);
                    else WriteUInt16BE(ms, (ushort)n);
                }
                for (int r = 0; r < totalRows; r++) ms.Write(packedRows[r]);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
            return;
        }

        byte[] copy = allPlanar.ToArray();
        if (comp == PsdCompression.ZipPrediction)
        {
            for (int c = 0; c < channels; c++)
                PsdChannelCompression.ApplyHorizontalPrediction(copy.AsSpan(c * planeSize, planeSize), w, h, depth);
        }
        ms.Write(PsdChannelCompression.CompressZlib(copy));
    }

    private static void DeinterleaveToPlanar(ReadOnlySpan<byte> interleaved, int w, int h, int depth, int channels, Span<byte> allPlanar, int planeSize)
    {
        int pixelCount = checked(w * h);
        if (depth == 8)
        {
            if (channels == 1)
            {
                interleaved[..pixelCount].CopyTo(allPlanar[..planeSize]);
                return;
            }
            Span<byte> p0 = allPlanar[..planeSize];
            Span<byte> p1 = allPlanar.Slice(planeSize, planeSize);
            Span<byte> p2 = allPlanar.Slice(planeSize * 2, planeSize);
            Span<byte> p3 = channels >= 4 ? allPlanar.Slice(planeSize * 3, planeSize) : [];
            int step = channels == 3 ? 3 : 4;
            for (int i = 0; i < pixelCount; i++)
            {
                int si = i * step;
                p0[i] = interleaved[si];
                p1[i] = interleaved[si + 1];
                p2[i] = interleaved[si + 2];
                if (channels >= 4) p3[i] = interleaved[si + 3];
            }
        }
        else if (depth == 16)
        {
            if (channels == 1)
            {
                for (int i = 0; i < pixelCount; i++)
                {
                    ushort v = BinaryPrimitives.ReadUInt16LittleEndian(interleaved.Slice(i * 2, 2));
                    BinaryPrimitives.WriteUInt16BigEndian(allPlanar.Slice(i * 2, 2), v);
                }
                return;
            }
            Span<byte> p0 = allPlanar[..planeSize];
            Span<byte> p1 = allPlanar.Slice(planeSize, planeSize);
            Span<byte> p2 = allPlanar.Slice(planeSize * 2, planeSize);
            Span<byte> p3 = channels >= 4 ? allPlanar.Slice(planeSize * 3, planeSize) : [];
            int step = channels == 3 ? 6 : 8;
            for (int i = 0; i < pixelCount; i++)
            {
                int si = i * step, di = i * 2;
                BinaryPrimitives.WriteUInt16BigEndian(p0.Slice(di, 2), BinaryPrimitives.ReadUInt16LittleEndian(interleaved.Slice(si, 2)));
                BinaryPrimitives.WriteUInt16BigEndian(p1.Slice(di, 2), BinaryPrimitives.ReadUInt16LittleEndian(interleaved.Slice(si + 2, 2)));
                BinaryPrimitives.WriteUInt16BigEndian(p2.Slice(di, 2), BinaryPrimitives.ReadUInt16LittleEndian(interleaved.Slice(si + 4, 2)));
                if (channels >= 4)
                    BinaryPrimitives.WriteUInt16BigEndian(p3.Slice(di, 2), BinaryPrimitives.ReadUInt16LittleEndian(interleaved.Slice(si + 6, 2)));
            }
        }
        else if (depth == 32)
        {
            Span<byte> p0 = allPlanar[..planeSize];
            Span<byte> p1 = allPlanar.Slice(planeSize, planeSize);
            Span<byte> p2 = allPlanar.Slice(planeSize * 2, planeSize);
            Span<byte> p3 = channels >= 4 ? allPlanar.Slice(planeSize * 3, planeSize) : [];
            for (int i = 0; i < pixelCount; i++)
            {
                int si = i * 16, di = i * 4;
                BinaryPrimitives.WriteSingleBigEndian(p0.Slice(di, 4), BinaryPrimitives.ReadSingleLittleEndian(interleaved.Slice(si, 4)));
                BinaryPrimitives.WriteSingleBigEndian(p1.Slice(di, 4), BinaryPrimitives.ReadSingleLittleEndian(interleaved.Slice(si + 4, 4)));
                BinaryPrimitives.WriteSingleBigEndian(p2.Slice(di, 4), BinaryPrimitives.ReadSingleLittleEndian(interleaved.Slice(si + 8, 4)));
                if (channels >= 4)
                    BinaryPrimitives.WriteSingleBigEndian(p3.Slice(di, 4), BinaryPrimitives.ReadSingleLittleEndian(interleaved.Slice(si + 12, 4)));
            }
        }
    }

    private static void SelectEncodingLayout(
        in PixmapInfo info, out int depth, out PsdColorMode mode, out int channels, out PixelFormat workFmt)
    {
        bool opaque = info.AlphaType == AlphaType.Opaque ||
                      info.Format is PixelFormat.Rgb565 or PixelFormat.Rgb888 or PixelFormat.Rgb888x or PixelFormat.Rgb161616 or PixelFormat.Gray8 or PixelFormat.Gray16;

        switch (info.Format)
        {
            case PixelFormat.Gray8:
                depth = 8; mode = PsdColorMode.Grayscale; channels = 1; workFmt = PixelFormat.Gray8;
                break;
            case PixelFormat.Alpha8:
                depth = 8; mode = PsdColorMode.Grayscale; channels = 2; workFmt = PixelFormat.Alpha8;
                break;
            case PixelFormat.Gray16:
                depth = 16; mode = PsdColorMode.Grayscale; channels = 1; workFmt = PixelFormat.Gray16;
                break;
            case PixelFormat.Rgb161616:
                depth = 16; mode = PsdColorMode.Rgb; channels = 3; workFmt = PixelFormat.Rgb161616;
                break;
            case PixelFormat.Rgba16161616:
            case PixelFormat.Rgba1010102:
                depth = 16; mode = PsdColorMode.Rgb;
                channels = opaque ? 3 : 4;
                workFmt = opaque ? PixelFormat.Rgb161616 : PixelFormat.Rgba16161616;
                break;
            case PixelFormat.RgbaF16:
            case PixelFormat.RgbaF32:
                depth = 32; mode = PsdColorMode.Rgb;
                channels = opaque ? 3 : 4;
                workFmt = PixelFormat.RgbaF32;
                break;
            default:
                depth = 8; mode = PsdColorMode.Rgb;
                channels = opaque ? 3 : 4;
                workFmt = opaque ? PixelFormat.Rgb888 : PixelFormat.Rgba8888;
                break;
        }
    }

    private static PsdCompression ResolveCompression(PsdCompression? requested, int depth)
    {
        if (requested.HasValue)
        {
            // PackBits RLE 僅適用於 8-bit 掃描線；16/32-bit 自動升級為 ZipPrediction
            if (requested.Value == PsdCompression.RlePackBits && depth > 8)
                return PsdCompression.ZipPrediction;
            return requested.Value;
        }
        return depth > 8 ? PsdCompression.ZipPrediction : PsdCompression.RlePackBits;
    }

    private static PsdCompression ResolveMergedCompression(PsdCompression? requested, int depth, int width, bool isPsb)
    {
        if (requested.HasValue)
        {
            if (requested.Value == PsdCompression.RlePackBits && (depth > 8 || (!isPsb && PsdChannelCompression.PackBitsMaxLength(PsdChannelCompression.GetScanlineByteLength(width, depth)) > ushort.MaxValue)))
                return PsdCompression.Raw;
            return requested.Value;
        }
        // Photoshop Merged Image Data only supports Raw (0) and RLE (1).
        if (depth > 8) return PsdCompression.Raw;
        if (!isPsb && PsdChannelCompression.PackBitsMaxLength(PsdChannelCompression.GetScanlineByteLength(width, depth)) > ushort.MaxValue)
            return PsdCompression.Raw;
        return PsdCompression.RlePackBits;
    }

    private static void WriteFileHeader(Stream ms, bool isPsb, int channels, int w, int h, int depth, PsdColorMode mode)
    {
        ms.Write("8BPS"u8);
        WriteUInt16BE(ms, isPsb ? (ushort)2 : (ushort)1);
        Span<byte> zero6 = stackalloc byte[6];
        zero6.Clear();
        ms.Write(zero6);
        WriteUInt16BE(ms, (ushort)channels);
        WriteUInt32BE(ms, (uint)h);
        WriteUInt32BE(ms, (uint)w);
        WriteUInt16BE(ms, (ushort)depth);
        WriteUInt16BE(ms, (ushort)mode);
    }

    private static void WriteImageResources(Stream ms, ColorSpace cs, in PsdEncodeOptions options)
    {
        using var res = new MemoryStream();

        // 0x03ED ResolutionInfo (16 bytes)
        float dpi = options.Dpi > 0f ? options.Dpi : 72f;
        uint fixedDpi = (uint)Math.Clamp((long)MathF.Round(dpi * 65536f), 65536L, 655360000L);
        res.Write("8BIM"u8);
        WriteUInt16BE(res, 0x03ED);
        WriteUInt16BE(res, 0); // empty Pascal name (2 bytes padded)
        WriteUInt32BE(res, 16);
        WriteUInt32BE(res, fixedDpi);
        WriteUInt16BE(res, 1); // pixels per inch
        WriteUInt16BE(res, 1); // width unit = inches
        WriteUInt32BE(res, fixedDpi);
        WriteUInt16BE(res, 1);
        WriteUInt16BE(res, 1);

        // 0x040F ICC Profile
        ReadOnlySpan<byte> icc = cs.IccProfileBytes;
        if (options.WriteIccProfile && !icc.IsEmpty)
        {
            res.Write("8BIM"u8);
            WriteUInt16BE(res, 0x040F);
            WriteUInt16BE(res, 0);
            WriteUInt32BE(res, (uint)icc.Length);
            res.Write(icc);
            if ((icc.Length & 1) != 0) res.WriteByte(0);
        }

        byte[] resBytes = res.ToArray();
        WriteUInt32BE(ms, (uint)resBytes.Length);
        ms.Write(resBytes);
    }

    private static void WriteInt16BE(Stream s, short v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteInt16BigEndian(b, v); s.Write(b); }
    private static void WriteUInt16BE(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
    private static void WriteInt32BE(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
    private static void WriteUInt32BE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
    private static void WriteUInt64BE(Stream s, ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64BigEndian(b, v); s.Write(b); }
}
