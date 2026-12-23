using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Jxl;

/// <summary>
/// Streaming ISO/IEC 18181-1 JPEG XL decoder supporting still images (Modular &amp; VarDCT),
/// ISOBMFF containers (<c>jxlc</c>/<c>jxlp</c>), and multi-frame animated JXL with blending &amp; reference slots.
/// </summary>
public sealed class JxlAnimationDecoder : IAnimatedImageDecoder
{
    private readonly ReadOnlyMemory<byte> _codestream;
    private readonly JxlSizeHeader _size;
    private readonly JxlImageMetadata _meta;
    private readonly int _framesStartByte;
    private int _currentByte;
    private bool _reachedEnd;
    private bool _disposed;

    private byte[]? _canvas;
    private byte[]?[]? _references;
    private readonly bool[] _hasSavedReference = new bool[4];
    private int _decodedFrameCount;

    internal string? LastError { get; private set; }

    internal JxlAnimationDecoder(
        ReadOnlyMemory<byte> codestream,
        JxlSizeHeader size,
        JxlImageMetadata meta,
        int framesStartByte)
    {
        _codestream = codestream;
        _size = size;
        _meta = meta;
        _framesStartByte = framesStartByte;
        _currentByte = framesStartByte;
    }

    private byte[] EnsureCanvas()
    {
        if (_canvas is not null) return _canvas;
        _canvas = new byte[_size.Width * _size.Height * 4];
        if (_meta.AlphaChannelIndex < 0)
        {
            for (int p = 3; p < _canvas.Length; p += 4)
                _canvas[p] = 255;
        }
        return _canvas;
    }

    private byte[] EnsureReference(int idx)
    {
        _references ??= new byte[4][];
        byte[]? buf = _references[idx];
        if (buf is not null) return buf;
        buf = new byte[_size.Width * _size.Height * 4];
        if (_meta.AlphaChannelIndex < 0)
        {
            for (int p = 3; p < buf.Length; p += 4)
                buf[p] = 255;
        }
        _references[idx] = buf;
        return buf;
    }

    public int Width => _size.Width;
    public int Height => _size.Height;
    public int FrameCount => -1; // JXL codestream does not store total frame count up front
    public int LoopCount => _meta.HaveAnimation ? (int)_meta.Animation.NumLoops : 0;
    public bool HasAnimation => _meta.HaveAnimation;

    internal static bool TryOpen(
        ReadOnlyMemory<byte> encodedBytes,
        [NotNullWhen(true)] out JxlAnimationDecoder? decoder,
        out string? error)
    {
        decoder = null;
        error = null;

        if (!JxlContainerHelper.TryExtractCodestream(encodedBytes.Span, out ReadOnlySpan<byte> csSpan, out byte[]? joined))
        {
            error = "JXL_DECODE_FAILED: Invalid JPEG XL codestream or container signature.";
            return false;
        }

        ReadOnlyMemory<byte> csMem = joined is not null
            ? joined
            : (csSpan.Length == encodedBytes.Length ? encodedBytes : csSpan.ToArray());

        var br = new JxlBitReader(csMem.Span[2..]);
        if (!JxlSizeHeader.TryRead(ref br, out JxlSizeHeader size))
        {
            error = "JXL_DECODE_FAILED: Failed to parse JPEG XL SizeHeader.";
            return false;
        }
        if (!JxlImageMetadata.TryRead(ref br, out JxlImageMetadata meta))
        {
            error = "JXL_DECODE_FAILED: Failed to parse JPEG XL ImageMetadata.";
            return false;
        }

        if (meta.ColourEncoding.WantIcc)
        {
            br.ZeroPadToByte();
            if (!JxlIccReader.TryRead(ref br, out byte[] icc))
            {
                error = "JXL_DECODE_FAILED: Failed to parse embedded ICC profile.";
                return false;
            }
            meta.IccProfile = icc;
        }

        br.ZeroPadToByte();
        int framesStart = 2 + br.BytePosition;

        if (meta.HavePreview)
        {
            // Skip preview frame if present (parsed similarly to a regular frame)
            if (!TrySkipPreviewFrame(csMem.Span, size, meta, ref framesStart))
            {
                error = "JXL_DECODE_FAILED: Failed to skip JPEG XL preview frame.";
                return false;
            }
        }

        decoder = new JxlAnimationDecoder(csMem, size, meta, framesStart);
        return true;
    }

    private static bool TrySkipPreviewFrame(
        ReadOnlySpan<byte> cs, JxlSizeHeader size, JxlImageMetadata meta, ref int offset)
    {
        if (offset >= cs.Length) return false;
        var br = new JxlBitReader(cs[offset..]);
        if (!JxlFrameHeader.TryRead(size, meta, ref br, out JxlFrameHeader fh)) return false;
        if (!JxlToc.TryRead(fh.TotalSectionCount, ref br, out JxlToc toc)) return false;
        offset += toc.DataStartOffset + toc.TotalSize;
        return offset <= cs.Length;
    }

    public bool TryReadNextFrame(out ImageFrame frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = default;
        if (_reachedEnd) return false;

        ReadOnlySpan<byte> cs = _codestream.Span;
        while (_currentByte < cs.Length && !_reachedEnd)
        {
            var br = new JxlBitReader(cs[_currentByte..]);
            if (!JxlFrameHeader.TryRead(_size, _meta, ref br, out JxlFrameHeader fh))
            {
                LastError = $"FRAME_HEADER_FAILED at byte {_currentByte} (bitsRead={br.BitsRead}, err={br.HasError})";
                return false;
            }

            if (!JxlToc.TryRead(fh.TotalSectionCount, ref br, out JxlToc toc))
            {
                LastError = $"TOC_FAILED at byte {_currentByte} (sections={fh.TotalSectionCount}, enc={fh.Encoding}, groups={fh.NumGroups}, passes={fh.NumPasses})";
                return false;
            }

            int dataStart = _currentByte + toc.DataStartOffset;
            if (dataStart + toc.TotalSize > cs.Length)
            {
                LastError = $"TOC_OVERFLOW dataStart={dataStart} total={toc.TotalSize} csLen={cs.Length} (enc={fh.Encoding}, sections={fh.TotalSectionCount}, groups={fh.NumGroups})";
                return false;
            }

            ReadOnlyMemory<byte> sectionData = _codestream.Slice(dataStart, toc.TotalSize);
            _currentByte = dataStart + toc.TotalSize;

            if (!TryDecodeFramePixels(fh, _meta, sectionData, toc, out byte[] frameRgba, out string? frameErr))
            {
                LastError = frameErr ?? "FRAME_DECODE_FAILED";
                return false;
            }

            if (fh.IsLast) _reachedEnd = true;

            if (fh.FrameType == JxlFrameType.LfFrame)
                continue;

            bool fullFrameReplace =
                fh.BlendingInfo.Mode == JxlBlendMode.Replace &&
                !fh.HaveCrop &&
                fh.FrameWidth == _size.Width &&
                fh.FrameHeight == _size.Height &&
                fh.CropX0 == 0 &&
                fh.CropY0 == 0;

            byte[] composed;
            if (fullFrameReplace)
            {
                composed = frameRgba;
            }
            else
            {
                int srcRef = JxlMath.Clamp(fh.BlendingInfo.Source, 0, 3);
                byte[] targetBase = _hasSavedReference[srcRef]
                    ? EnsureReference(srcRef)
                    : (_decodedFrameCount == 0 ? EnsureCanvas() : EnsureReference(srcRef));

                composed = new byte[_size.Width * _size.Height * 4];
                if (fh.BlendingInfo.Mode != JxlBlendMode.Replace || fh.HaveCrop)
                    targetBase.CopyTo(composed, 0);

                JxlRestorationAndColor.BlendFrame(
                    composed, _size.Width, _size.Height,
                    frameRgba, fh.FrameWidth, fh.FrameHeight,
                    fh.CropX0, fh.CropY0,
                    fh.BlendingInfo.Mode,
                    fh.BlendingInfo.Clamp);
            }

            if (fh.SaveAsReference > 0 && fh.SaveAsReference <= 3)
            {
                composed.CopyTo(EnsureReference(fh.SaveAsReference), 0);
                _hasSavedReference[fh.SaveAsReference] = true;
            }
            if (fh.FrameType == JxlFrameType.ReferenceOnly)
            {
                if (fh.SaveAsReference >= 0 && fh.SaveAsReference <= 3)
                {
                    composed.CopyTo(EnsureReference(fh.SaveAsReference), 0);
                    _hasSavedReference[fh.SaveAsReference] = true;
                }
                continue;
            }

            if (!fh.IsLast || _canvas is not null)
                composed.CopyTo(EnsureCanvas(), 0);
            _decodedFrameCount++;

            int durationMs = _meta.HaveAnimation ? _meta.Animation.DurationMs(fh.Duration) : 0;
            bool hasAlpha = _meta.AlphaChannelIndex >= 0 && RgbaImage.HasAnyNonOpaqueAlpha(composed, _size.Width, _size.Height);
            frame = new ImageFrame(new RgbaImage(_size.Width, _size.Height, composed, hasAlpha), durationMs);
            return true;
        }

        return false;
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _currentByte = _framesStartByte;
        _reachedEnd = false;
        _decodedFrameCount = 0;
        Array.Clear(_hasSavedReference);
        if (_canvas is not null)
        {
            Array.Clear(_canvas);
            if (_meta.AlphaChannelIndex < 0)
            {
                for (int p = 3; p < _canvas.Length; p += 4)
                    _canvas[p] = 255;
            }
        }
        if (_references is not null)
        {
            bool hasAlphaChannel = _meta.AlphaChannelIndex >= 0;
            for (int i = 0; i < 4; i++)
            {
                byte[]? refBuf = _references[i];
                if (refBuf is null) continue;
                Array.Clear(refBuf);
                if (!hasAlphaChannel)
                {
                    for (int p = 3; p < refBuf.Length; p += 4)
                        refBuf[p] = 255;
                }
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
    }

    internal static bool TryDecodeFramePixels(
        JxlFrameHeader fh,
        JxlImageMetadata meta,
        ReadOnlyMemory<byte> sectionData,
        JxlToc toc,
        out byte[] rgba,
        out string? error)
    {
        rgba = [];
        error = null;

        if (fh.Encoding == JxlFrameEncoding.Modular)
            return TryDecodeModularFrame(fh, meta, sectionData.Span, toc, out rgba, out error);

        if (!JxlVarDctFrameDecoder.TryDecodeVarDctFrame(
            fh, meta, sectionData, toc, out float[][] xyb, out float[]? alpha, out float[] sigmaMap, out error))
            return false;

        float[] r0 = xyb[0], r1 = xyb[1], r2 = xyb[2], rSigma = sigmaMap;
        float[]? rAlpha = alpha;
        try
        {
            int ew = fh.EncodedWidth;
            int eh = fh.EncodedHeight;
            int xBlocks = JxlMath.DivCeil(ew, 8);
            JxlRestorationAndColor.ApplyGaborish(xyb, ew, eh, fh.RestorationFilter);
            JxlRestorationAndColor.ApplyEpf(xyb, ew, eh, fh.RestorationFilter, sigmaMap, xBlocks);

            int fw = fh.FrameWidth;
            int fhH = fh.FrameHeight;
            if (fh.Upsampling > 1)
            {
                for (int c = 0; c < 3; c++)
                    xyb[c] = CropPlane(JxlRestorationAndColor.Upsample(xyb[c], ew, eh, fh.Upsampling), ew * fh.Upsampling, eh * fh.Upsampling, fw, fhH);
                if (alpha is not null)
                    alpha = CropPlane(JxlRestorationAndColor.Upsample(alpha, ew, eh, fh.Upsampling), ew * fh.Upsampling, eh * fh.Upsampling, fw, fhH);
            }

            int alphaIdx = meta.AlphaChannelIndex;
            bool assoc = alphaIdx >= 0 && meta.ExtraChannels[alphaIdx].AlphaAssociated;
            if (meta.XybEncoded)
                rgba = JxlRestorationAndColor.OpsinToRgba8(xyb, alpha, fw, fhH, meta.OpsinInverseMatrix, meta.ColourEncoding, assoc);
            else
                rgba = JxlRestorationAndColor.LinearToRgba8(xyb, alpha, fw, fhH, meta.ColourEncoding, assoc);
            return true;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(r0);
            ArrayPool<float>.Shared.Return(r1);
            ArrayPool<float>.Shared.Return(r2);
            ArrayPool<float>.Shared.Return(rSigma);
            if (rAlpha is not null)
                ArrayPool<float>.Shared.Return(rAlpha);
        }
    }

    private static bool TryDecodeModularFrame(
        JxlFrameHeader fh,
        JxlImageMetadata meta,
        ReadOnlySpan<byte> sectionData,
        JxlToc toc,
        out byte[] rgba,
        out string? error)
    {
        rgba = [];
        error = null;

        int w = fh.EncodedWidth;
        int h = fh.EncodedHeight;
        int colorCh = meta.ColorChannelCount;
        int totalCh = colorCh + meta.ExtraChannels.Count;
        var img = JxlModularImage.Create(w, h, meta.BitsPerSample, totalCh);

        // Read LfGlobal (section 0)
        var lfGlobalBr = new JxlBitReader(sectionData.Slice(toc.Offsets[0], toc.Sizes[0]));
        if (!JxlRestorationAndColor.SkipOptionalLfGlobal(ref lfGlobalBr, fh))
        {
            error = "JXL_MODULAR_LFGLOBAL_FAILED: Unsupported optional LfGlobal feature (patches/splines).";
            return false;
        }
        if (!JxlLfChannelDequant.TryRead(ref lfGlobalBr, out JxlLfChannelDequant lfDequant))
        {
            error = "JXL_MODULAR_LFGLOBAL_FAILED: Invalid LfChannelDequant.";
            return false;
        }

        bool hasTree = lfGlobalBr.ReadBool();
        JxlMaTree? globalTree = null;
        if (hasTree)
        {
            if (!JxlMaTree.TryDecode(ref lfGlobalBr, out globalTree))
            {
                error = "JXL_MODULAR_TREE_FAILED: Failed to decode GlobalModular MA tree.";
                return false;
            }
        }

        if (!JxlModularDecoder.TryDecodeStream(
            ref lfGlobalBr, img, 0, globalTree,
            decodeGroupHeader: true, decodeGlobalOnly: true, maxPixelsPerGroup: fh.GroupDim))
        {
            error = "JXL_MODULAR_STREAM_FAILED: Failed to decode GlobalModular stream.";
            return false;
        }

        bool singleSection = fh.NumPasses == 1 && fh.NumGroups == 1;
        if (!singleSection)
        {
            // Decode pass groups for channels larger than GroupDim
            for (int gIdx = 0; gIdx < fh.NumGroups; gIdx++)
            {
                int gx = gIdx % fh.NumGroupsX;
                int gy = gIdx / fh.NumGroupsX;
                int x0 = gx * fh.GroupDim;
                int y0 = gy * fh.GroupDim;
                var (gw, gh) = fh.GroupDimensions(gx, gy);
                if (gw <= 0 || gh <= 0) continue;

                int secIdx = fh.PassGroupSection(0, gIdx);
                if (secIdx >= toc.Sizes.Length || toc.Sizes[secIdx] == 0) continue;

                var subImg = JxlModularImage.Create(gw, gh, meta.BitsPerSample, totalCh);
                subImg.WpParams = img.WpParams;
                var gBr = new JxlBitReader(sectionData.Slice(toc.Offsets[secIdx], toc.Sizes[secIdx]));
                int streamId = 1 + fh.NumLfGroups + gIdx;
                if (!JxlModularDecoder.TryDecodeStream(
                    ref gBr, subImg, streamId, globalTree, decodeGroupHeader: true, decodeGlobalOnly: false))
                {
                    error = $"JXL_MODULAR_GROUP_FAILED: Failed to decode Modular group {gIdx}.";
                    return false;
                }
                JxlModularDecoder.ApplyInverseTransforms(subImg);

                for (int c = 0; c < totalCh && c < subImg.Channels.Count; c++)
                {
                    for (int y = 0; y < gh; y++)
                        for (int x = 0; x < gw; x++)
                            img.Channels[c].Set(x0 + x, y0 + y, subImg.Channels[c].Get(x, y));
                }
            }
        }

        JxlModularDecoder.ApplyInverseTransforms(img);

        int alphaIdx = meta.AlphaChannelIndex;
        int alphaChIdx = alphaIdx >= 0 ? colorCh + alphaIdx : -1;

        if (meta.XybEncoded && colorCh >= 3)
        {
            // ISO/IEC 18181-1 §G.2.2 / §H: Modular XYB stores (Y, X, B-Y) scaled by LfChannelDequant.DcQuant.
            int n = w * h;
            float[][] xyb = [new float[n], new float[n], new float[n]];
            float sy = lfDequant.DcQuant[1];
            float sx = lfDequant.DcQuant[0];
            float sb = lfDequant.DcQuant[2];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w) + x;
                    float yv = img.Channels[0].Get(x, y) * sy;
                    xyb[1][i] = yv;
                    xyb[0][i] = img.Channels[1].Get(x, y) * sx;
                    xyb[2][i] = (img.Channels[2].Get(x, y) * sb) + yv;
                }
            }

            float[]? alphaPlane = null;
            if (alphaChIdx >= 0 && alphaChIdx < img.Channels.Count)
            {
                float aMax = Math.Max(1, (1 << meta.ExtraChannels[alphaIdx].BitsPerSample) - 1);
                alphaPlane = new float[n];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        alphaPlane[(y * w) + x] = img.Channels[alphaChIdx].Get(x, y) / aMax;
            }

            JxlRestorationAndColor.ApplyGaborish(xyb, w, h, fh.RestorationFilter);
            int fw = fh.FrameWidth;
            int fhH = fh.FrameHeight;
            if (fh.Upsampling > 1)
            {
                for (int c = 0; c < 3; c++)
                    xyb[c] = CropPlane(JxlRestorationAndColor.Upsample(xyb[c], w, h, fh.Upsampling), w * fh.Upsampling, h * fh.Upsampling, fw, fhH);
                if (alphaPlane is not null)
                    alphaPlane = CropPlane(JxlRestorationAndColor.Upsample(alphaPlane, w, h, fh.Upsampling), w * fh.Upsampling, h * fh.Upsampling, fw, fhH);
            }

            JxlRestorationAndColor.OpsinToLinearRgb(xyb, fw, fhH, meta.OpsinInverseMatrix, meta.IntensityTarget);
            bool assoc = alphaIdx >= 0 && meta.ExtraChannels[alphaIdx].AlphaAssociated;
            rgba = JxlRestorationAndColor.LinearToRgba8(xyb, alphaPlane, fw, fhH, meta.ColourEncoding, assoc);
            return true;
        }

        // Convert integer Modular channels to RGBA8
        int maxSample = (1 << meta.BitsPerSample) - 1;
        if (maxSample <= 0) maxSample = 255;
        float invMax = 255f / maxSample;

        rgba = new byte[fh.FrameWidth * fh.FrameHeight * 4];
        for (int y = 0; y < fh.FrameHeight; y++)
        {
            int sy = Math.Min(h - 1, y / Math.Max(1, fh.Upsampling));
            for (int x = 0; x < fh.FrameWidth; x++)
            {
                int sx = Math.Min(w - 1, x / Math.Max(1, fh.Upsampling));
                int o = ((y * fh.FrameWidth) + x) * 4;
                if (colorCh == 1)
                {
                    byte g = (byte)JxlMath.Clamp((int)MathF.Round(img.Channels[0].Get(sx, sy) * invMax), 0, 255);
                    rgba[o] = g;
                    rgba[o + 1] = g;
                    rgba[o + 2] = g;
                }
                else
                {
                    rgba[o] = (byte)JxlMath.Clamp((int)MathF.Round(img.Channels[0].Get(sx, sy) * invMax), 0, 255);
                    rgba[o + 1] = (byte)JxlMath.Clamp((int)MathF.Round(img.Channels[1].Get(sx, sy) * invMax), 0, 255);
                    rgba[o + 2] = (byte)JxlMath.Clamp((int)MathF.Round(img.Channels[2].Get(sx, sy) * invMax), 0, 255);
                }
                if (alphaChIdx >= 0 && alphaChIdx < img.Channels.Count)
                {
                    int aMax = (1 << meta.ExtraChannels[alphaIdx].BitsPerSample) - 1;
                    float aScale = 255f / Math.Max(1, aMax);
                    rgba[o + 3] = (byte)JxlMath.Clamp((int)MathF.Round(img.Channels[alphaChIdx].Get(sx, sy) * aScale), 0, 255);
                }
                else
                {
                    rgba[o + 3] = 255;
                }
            }
        }
        return true;
    }

    private static float[] CropPlane(float[] src, int sw, int sh, int dw, int dh)
    {
        if (sw == dw && sh == dh) return src;
        float[] dst = new float[dw * dh];
        for (int y = 0; y < dh && y < sh; y++)
            Array.Copy(src, y * sw, dst, y * dw, Math.Min(sw, dw));
        return dst;
    }

    /// <summary>Decodes the first visual frame directly into a high-bit-depth <see cref="Pixmap"/>.</summary>
    internal bool TryReadNextFramePixmap(PixelFormat? targetFormat, [NotNullWhen(true)] out Pixmap? pixmap, out string? error)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        pixmap = null;
        error = null;
        if (_reachedEnd) return false;

        ReadOnlySpan<byte> cs = _codestream.Span;
        while (_currentByte < cs.Length && !_reachedEnd)
        {
            var br = new JxlBitReader(cs[_currentByte..]);
            if (!JxlFrameHeader.TryRead(_size, _meta, ref br, out JxlFrameHeader fh))
            {
                error = $"FRAME_HEADER_FAILED at byte {_currentByte}";
                return false;
            }
            if (!JxlToc.TryRead(fh.TotalSectionCount, ref br, out JxlToc toc))
            {
                error = $"TOC_FAILED at byte {_currentByte}";
                return false;
            }
            int dataStart = _currentByte + toc.DataStartOffset;
            if (dataStart + toc.TotalSize > cs.Length)
            {
                error = "TOC_OVERFLOW";
                return false;
            }
            ReadOnlyMemory<byte> sectionMem = _codestream.Slice(dataStart, toc.TotalSize);
            ReadOnlySpan<byte> sectionData = sectionMem.Span;
            _currentByte = dataStart + toc.TotalSize;
            if (fh.IsLast) _reachedEnd = true;
            if (fh.FrameType == JxlFrameType.LfFrame || fh.FrameType == JxlFrameType.ReferenceOnly)
                continue;

            if (fh.Encoding == JxlFrameEncoding.VarDct)
            {
                if (!JxlVarDctFrameDecoder.TryDecodeVarDctFrame(
                    fh, _meta, sectionMem, toc, out float[][] xyb, out float[]? alpha, out float[] sigmaMap, out error))
                    return false;
                float[] r0 = xyb[0], r1 = xyb[1], r2 = xyb[2], rSigma = sigmaMap;
                float[]? rAlpha = alpha;
                try
                {
                    int ew = fh.EncodedWidth, eh = fh.EncodedHeight;
                    JxlRestorationAndColor.ApplyGaborish(xyb, ew, eh, fh.RestorationFilter);
                    JxlRestorationAndColor.ApplyEpf(xyb, ew, eh, fh.RestorationFilter, sigmaMap, JxlMath.DivCeil(ew, 8));
                    int fw = fh.FrameWidth, fhH = fh.FrameHeight;
                    if (fh.Upsampling > 1)
                    {
                        for (int c = 0; c < 3; c++)
                            xyb[c] = CropPlane(JxlRestorationAndColor.Upsample(xyb[c], ew, eh, fh.Upsampling), ew * fh.Upsampling, eh * fh.Upsampling, fw, fhH);
                        if (alpha is not null)
                            alpha = CropPlane(JxlRestorationAndColor.Upsample(alpha, ew, eh, fh.Upsampling), ew * fh.Upsampling, eh * fh.Upsampling, fw, fhH);
                    }
                    if (_meta.XybEncoded)
                        JxlRestorationAndColor.OpsinToLinearRgb(xyb, fw, fhH, _meta.OpsinInverseMatrix, _meta.IntensityTarget);
                    int aIdx = _meta.AlphaChannelIndex;
                    bool assoc = aIdx >= 0 && _meta.ExtraChannels[aIdx].AlphaAssociated;
                    pixmap = JxlRestorationAndColor.LinearToPixmap(xyb, alpha, fw, fhH, _meta.ColourEncoding, assoc, targetFormat);
                    return true;
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(r0);
                    ArrayPool<float>.Shared.Return(r1);
                    ArrayPool<float>.Shared.Return(r2);
                    ArrayPool<float>.Shared.Return(rSigma);
                    if (rAlpha is not null)
                        ArrayPool<float>.Shared.Return(rAlpha);
                }
            }

            if (_meta.BitsPerSample > 8 &&
                TryDecodeModularFramePixmap(fh, _meta, sectionData, toc, targetFormat, out pixmap, out error))
                return true;

            if (!TryDecodeModularFrame(fh, _meta, sectionData, toc, out byte[] rgba, out error))
                return false;
            Pixmap basePm = Pixmap.FromRgbaImage(new RgbaImage(fh.FrameWidth, fh.FrameHeight, rgba, _meta.AlphaChannelIndex >= 0));
            pixmap = targetFormat.HasValue && targetFormat.Value != basePm.Info.Format
                ? basePm.ConvertTo(basePm.Info with { Format = targetFormat.Value })
                : basePm;
            return true;
        }
        return false;
    }

    private static bool TryDecodeModularFramePixmap(
        JxlFrameHeader fh, JxlImageMetadata meta, ReadOnlySpan<byte> sectionData, JxlToc toc,
        PixelFormat? targetFormat, [NotNullWhen(true)] out Pixmap? pixmap, out string? error)
    {
        pixmap = null;
        error = null;
        int w = fh.EncodedWidth, h = fh.EncodedHeight;
        int colorCh = meta.ColorChannelCount;
        int totalCh = colorCh + meta.ExtraChannels.Count;
        var img = JxlModularImage.Create(w, h, meta.BitsPerSample, totalCh);

        var lfGlobalBr = new JxlBitReader(sectionData.Slice(toc.Offsets[0], toc.Sizes[0]));
        if (!JxlRestorationAndColor.SkipOptionalLfGlobal(ref lfGlobalBr, fh) ||
            !JxlLfChannelDequant.TryRead(ref lfGlobalBr, out JxlLfChannelDequant lfDequant))
            return false;
        JxlMaTree? globalTree = null;
        if (lfGlobalBr.ReadBool() && !JxlMaTree.TryDecode(ref lfGlobalBr, out globalTree))
            return false;
        if (!JxlModularDecoder.TryDecodeStream(ref lfGlobalBr, img, 0, globalTree, true, true, fh.GroupDim))
            return false;

        if (!(fh.NumPasses == 1 && fh.NumGroups == 1))
        {
            for (int gIdx = 0; gIdx < fh.NumGroups; gIdx++)
            {
                int gx = gIdx % fh.NumGroupsX, gy = gIdx / fh.NumGroupsX;
                var (gw, gh) = fh.GroupDimensions(gx, gy);
                if (gw <= 0 || gh <= 0) continue;
                int secIdx = fh.PassGroupSection(0, gIdx);
                if (secIdx >= toc.Sizes.Length || toc.Sizes[secIdx] == 0) continue;
                var subImg = JxlModularImage.Create(gw, gh, meta.BitsPerSample, totalCh);
                subImg.WpParams = img.WpParams;
                var gBr = new JxlBitReader(sectionData.Slice(toc.Offsets[secIdx], toc.Sizes[secIdx]));
                int streamId = 1 + fh.NumLfGroups + gIdx;
                if (!JxlModularDecoder.TryDecodeStream(ref gBr, subImg, streamId, globalTree, true, false))
                    return false;
                JxlModularDecoder.ApplyInverseTransforms(subImg);
                for (int c = 0; c < totalCh && c < subImg.Channels.Count; c++)
                    for (int y = 0; y < gh; y++)
                        for (int x = 0; x < gw; x++)
                            img.Channels[c].Set((gx * fh.GroupDim) + x, (gy * fh.GroupDim) + y, subImg.Channels[c].Get(x, y));
            }
        }
        JxlModularDecoder.ApplyInverseTransforms(img);
        if (meta.XybEncoded)
            return false; // XYB modular handled cleanly by caller fallback or VarDCT path

        int maxSample = Math.Max(1, (1 << meta.BitsPerSample) - 1);
        int alphaIdx = meta.AlphaChannelIndex;
        int alphaChIdx = alphaIdx >= 0 ? colorCh + alphaIdx : -1;
        PixelFormat outFmt = targetFormat ?? (colorCh == 1 && alphaIdx < 0 ? PixelFormat.Gray16 : PixelFormat.Rgba16161616);
        var info = new PixmapInfo(
            fh.FrameWidth, fh.FrameHeight, outFmt,
            alphaIdx >= 0 ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            ColorManagement.ColorSpace.Srgb);
        int bpp = info.BytesPerPixel;
        byte[] bytes = new byte[checked(fh.FrameWidth * fh.FrameHeight * bpp)];
        Span<byte> span = bytes;
        float invMax = 1f / maxSample;
        float invA = alphaIdx >= 0 ? 1f / Math.Max(1, (1 << meta.ExtraChannels[alphaIdx].BitsPerSample) - 1) : 1f;
        _ = lfDequant;

        for (int y = 0; y < fh.FrameHeight; y++)
        {
            int sy = Math.Min(h - 1, y / Math.Max(1, fh.Upsampling));
            for (int x = 0; x < fh.FrameWidth; x++)
            {
                int sx = Math.Min(w - 1, x / Math.Max(1, fh.Upsampling));
                float r = Math.Clamp(img.Channels[0].Get(sx, sy) * invMax, 0f, 1f);
                float g = colorCh == 1 ? r : Math.Clamp(img.Channels[1].Get(sx, sy) * invMax, 0f, 1f);
                float b = colorCh == 1 ? r : Math.Clamp(img.Channels[2].Get(sx, sy) * invMax, 0f, 1f);
                float a = (alphaChIdx >= 0 && alphaChIdx < img.Channels.Count)
                    ? Math.Clamp(img.Channels[alphaChIdx].Get(sx, sy) * invA, 0f, 1f)
                    : 1f;
                PixelConverter.WritePixel(
                    span.Slice(((y * fh.FrameWidth) + x) * bpp, bpp),
                    outFmt, new ColorManagement.ColorF(r, g, b, a));
            }
        }
        pixmap = new Pixmap(info, bytes, fh.FrameWidth * bpp);
        return true;
    }
}
