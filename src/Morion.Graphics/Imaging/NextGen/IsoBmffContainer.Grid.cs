using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Imaging.NextGen;

public sealed record IsoBmffCleanAperture(int Width, int Height, int HorizOff, int VertOff);

public sealed record IsoBmffGridTile(ushort ItemId, byte[] Bitstream, byte[]? CodecConfig, int RotationDegrees, int? MirrorAxis, int Width = 0, int Height = 0);

public sealed class IsoBmffImageGrid
{
    private readonly List<IsoBmffGridTile> _tiles = [];

    public int Rows { get; init; }
    public int Columns { get; init; }
    public int OutputWidth { get; init; }
    public int OutputHeight { get; init; }
    public IReadOnlyList<IsoBmffGridTile> Tiles => _tiles;

    internal void AddTile(IsoBmffGridTile tile) => _tiles.Add(tile);
}

/// <summary>
/// ISOBMFF (<c>HEIF/AVIF</c>) 進階容器延伸：
/// 解析多 Extent <c>iloc</c>、<c>iref dimg</c> 與 <c>grid</c> 分塊拼貼影像（Tile Grid）、
/// <c>clap</c> 乾淨孔徑裁切與 <c>irot</c>/<c>imir</c> 後處理變換，並提供測試用 Grid 容器建構器。
/// </summary>
public static class IsoBmffGridHelper
{
    public static bool TryParseImageGridDescriptor(ReadOnlySpan<byte> payload, out int rows, out int cols, out int outW, out int outH)
    {
        rows = cols = outW = outH = 0;
        if (payload.Length < 8) return false;
        // ISO/IEC 23008-12 6.6.2.3.2 ImageGrid: version(1), flags(1), rows_minus_one(1), cols_minus_one(1), output_width(2 or 4), output_height(2 or 4)
        byte flags = payload[1];
        rows = payload[2] + 1;
        cols = payload[3] + 1;
        if ((flags & 1) == 0 && payload.Length >= 8)
        {
            outW = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(4, 2));
            outH = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(6, 2));
            return rows > 0 && cols > 0 && outW > 0 && outH > 0;
        }
        if ((flags & 1) != 0 && payload.Length >= 12)
        {
            outW = (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4));
            outH = (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(8, 4));
            return rows > 0 && cols > 0 && outW > 0 && outH > 0;
        }
        return false;
    }

    public static IsoBmffCleanAperture? ParseClap(ReadOnlySpan<byte> payload) =>
        TryParseClap(payload, out int cw, out int ch, out int hx, out int hy)
            ? new IsoBmffCleanAperture(cw, ch, hx, hy)
            : null;

    public static bool TryParseClap(ReadOnlySpan<byte> payload, out int cw, out int ch, out int hx, out int hy)
    {
        cw = ch = hx = hy = 0;
        if (payload.Length < 32) return false;
        int wNum = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(0, 4));
        int wDen = Math.Max(1, BinaryPrimitives.ReadInt32BigEndian(payload.Slice(4, 4)));
        int hNum = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(8, 4));
        int hDen = Math.Max(1, BinaryPrimitives.ReadInt32BigEndian(payload.Slice(12, 4)));
        int hxNum = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(16, 4));
        int hxDen = Math.Max(1, BinaryPrimitives.ReadInt32BigEndian(payload.Slice(20, 4)));
        int hyNum = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(24, 4));
        int hyDen = Math.Max(1, BinaryPrimitives.ReadInt32BigEndian(payload.Slice(28, 4)));

        cw = Math.Max(1, (int)MathF.Round((float)wNum / wDen));
        ch = Math.Max(1, (int)MathF.Round((float)hNum / hDen));
        hx = (int)MathF.Round((float)hxNum / hxDen);
        hy = (int)MathF.Round((float)hyNum / hyDen);
        return true;
    }

    /// <summary>
    /// 計算套用 <c>clap</c> → <c>irot</c> 後的輸出尺寸（與 <see cref="ApplyPostTransforms(RgbaImage, IsoBmffCleanAperture?, int, int?)"/> 的尺寸規則一致，但不處理像素）。
    /// 真實 HEIC（libheif）常以 64×64 的 <c>ispe</c> 搭配 <c>clap</c> 裁切成 64×48，因此對外回報尺寸必須套用此規則。
    /// </summary>
    public static void ComputeOutputSize(int w, int h, IsoBmffCleanAperture? clap, int rotDeg, out int outW, out int outH) =>
        ComputeOutputSize(w, h, clap is not null, clap?.Width ?? 0, clap?.Height ?? 0, rotDeg, out outW, out outH);

    public static void ComputeOutputSize(int w, int h, bool hasClap, int clapWidth, int clapHeight, int rotDeg, out int outW, out int outH)
    {
        outW = w;
        outH = h;
        if (hasClap && (clapWidth < w || clapHeight < h))
        {
            outW = Math.Clamp(clapWidth, 1, w);
            outH = Math.Clamp(clapHeight, 1, h);
        }
        if (rotDeg is 90 or 270) (outW, outH) = (outH, outW);
    }

    /// <summary>套用 ISO/IEC 23008-12 規定順序之後處理變換：<c>clap</c> → <c>irot</c> → <c>imir</c>。</summary>
    public static RgbaImage ApplyPostTransforms(
        RgbaImage source, IsoBmffCleanAperture? clap, int rotationDegrees, int? mirrorAxis)
    {
        ArgumentNullException.ThrowIfNull(source);
        int w = source.Width;
        int h = source.Height;
        byte[] transformed = ApplyPostTransforms(source.RgbaPixels, ref w, ref h, clap, rotationDegrees, mirrorAxis);
        return ReferenceEquals(transformed, source.RgbaPixels) && w == source.Width && h == source.Height
            ? source
            : new RgbaImage(w, h, transformed, source.HasNonOpaqueAlpha);
    }

    /// <summary>套用 ISO/IEC 23008-12 規定順序之後處理變換：<c>clap</c> → <c>irot</c> → <c>imir</c>。</summary>
    internal static byte[] ApplyPostTransforms(
        byte[] srcRgba, ref int w, ref int h, IsoBmffCleanAperture? clap, int rotDeg, int? mirrorAxis)
    {
        byte[] cur = srcRgba;

        if (clap is not null && (clap.Width < w || clap.Height < h))
        {
            int cw = Math.Clamp(clap.Width, 1, w);
            int ch = Math.Clamp(clap.Height, 1, h);
            int x0 = Math.Clamp(((w - cw) / 2) + clap.HorizOff, 0, w - cw);
            int y0 = Math.Clamp(((h - ch) / 2) + clap.VertOff, 0, h - ch);
            byte[] cropped = new byte[cw * ch * 4];
            for (int y = 0; y < ch; y++)
            {
                cur.AsSpan((((y0 + y) * w) + x0) * 4, cw * 4).CopyTo(cropped.AsSpan(y * cw * 4, cw * 4));
            }
            cur = cropped;
            w = cw;
            h = ch;
        }

        if (rotDeg is 90 or 180 or 270)
        {
            int dw = rotDeg is 90 or 270 ? h : w;
            int dh = rotDeg is 90 or 270 ? w : h;
            byte[] rotated = new byte[dw * dh * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    // irot specifies counter-clockwise angle * 90 deg
                    (int dx, int dy) = rotDeg switch
                    {
                        90 => (y, w - 1 - x),
                        180 => (w - 1 - x, h - 1 - y),
                        _ => (h - 1 - y, x)
                    };
                    cur.AsSpan(((y * w) + x) * 4, 4).CopyTo(rotated.AsSpan(((dy * dw) + dx) * 4, 4));
                }
            }
            cur = rotated;
            w = dw;
            h = dh;
        }

        if (mirrorAxis is 0 or 1)
        {
            byte[] mirrored = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int dx = mirrorAxis == 1 ? (w - 1 - x) : x;
                    int dy = mirrorAxis == 0 ? (h - 1 - y) : y;
                    cur.AsSpan(((y * w) + x) * 4, 4).CopyTo(mirrored.AsSpan(((dy * w) + dx) * 4, 4));
                }
            }
            cur = mirrored;
        }

        return cur;
    }

    /// <summary>套用 ISO/IEC 23008-12 後處理變換（<c>clap</c> → <c>irot</c> → <c>imir</c>）並保留完整高位深像素格式。</summary>
    public static Pixmap ApplyPostTransforms(
        Pixmap source, IsoBmffCleanAperture? clap, int rotationDegrees, int? mirrorAxis)
    {
        ArgumentNullException.ThrowIfNull(source);
        bool needClap = clap is not null && (clap.Width < source.Width || clap.Height < source.Height);
        bool needRot = rotationDegrees is 90 or 180 or 270;
        bool needMirror = mirrorAxis is 0 or 1;
        if (!needClap && !needRot && !needMirror) return source;

        int bpp = source.Info.BytesPerPixel;
        int w = source.Width;
        int h = source.Height;
        byte[] cur = new byte[checked(w * h * bpp)];
        ReadOnlySpan<byte> srcSpan = source.ReadOnlySpan;
        int rowBytes = w * bpp;
        for (int y = 0; y < h; y++)
            srcSpan.Slice(y * source.RowBytes, rowBytes).CopyTo(cur.AsSpan(y * rowBytes, rowBytes));

        if (needClap && clap is not null)
        {
            int cw = Math.Clamp(clap.Width, 1, w);
            int ch = Math.Clamp(clap.Height, 1, h);
            int x0 = Math.Clamp(((w - cw) / 2) + clap.HorizOff, 0, w - cw);
            int y0 = Math.Clamp(((h - ch) / 2) + clap.VertOff, 0, h - ch);
            byte[] cropped = new byte[checked(cw * ch * bpp)];
            for (int y = 0; y < ch; y++)
                cur.AsSpan((((y0 + y) * w) + x0) * bpp, cw * bpp).CopyTo(cropped.AsSpan(y * cw * bpp, cw * bpp));
            cur = cropped;
            w = cw;
            h = ch;
        }

        if (needRot)
        {
            int dw = rotationDegrees is 90 or 270 ? h : w;
            int dh = rotationDegrees is 90 or 270 ? w : h;
            byte[] rotated = new byte[checked(dw * dh * bpp)];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    (int dx, int dy) = rotationDegrees switch
                    {
                        90 => (y, w - 1 - x),
                        180 => (w - 1 - x, h - 1 - y),
                        _ => (h - 1 - y, x)
                    };
                    cur.AsSpan(((y * w) + x) * bpp, bpp).CopyTo(rotated.AsSpan(((dy * dw) + dx) * bpp, bpp));
                }
            }
            cur = rotated;
            w = dw;
            h = dh;
        }

        if (needMirror)
        {
            byte[] mirrored = new byte[checked(w * h * bpp)];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int dx = mirrorAxis == 1 ? (w - 1 - x) : x;
                    int dy = mirrorAxis == 0 ? (h - 1 - y) : y;
                    cur.AsSpan(((y * w) + x) * bpp, bpp).CopyTo(mirrored.AsSpan(((dy * w) + dx) * bpp, bpp));
                }
            }
            cur = mirrored;
        }

        return new Pixmap(source.Info with { Width = w, Height = h }, cur, w * bpp);
    }

    public static bool TryStitchTiles(
        IsoBmffImageGrid grid,
        Func<IsoBmffGridTile, RgbaImage?> decodeTile,
        [NotNullWhen(true)] out RgbaImage? stitched)
    {
        stitched = null;
        if (grid.OutputWidth <= 0 || grid.OutputHeight <= 0 ||
            (long)grid.OutputWidth * grid.OutputHeight > RgbaImage.MaxPixelCount ||
            (long)grid.Rows * grid.Columns > grid.Tiles.Count)
            return false;

        int outW = grid.OutputWidth, outH = grid.OutputHeight;
        byte[] dst = new byte[checked(outW * outH * 4)];
        bool hasAlpha = false;
        int curY = 0;

        for (int r = 0; r < grid.Rows; r++)
        {
            int curX = 0;
            int rowH = 0;
            for (int c = 0; c < grid.Columns; c++)
            {
                IsoBmffGridTile tile = grid.Tiles[(r * grid.Columns) + c];
                RgbaImage? tileImg = decodeTile(tile);
                if (tileImg is null) return false;
                rowH = Math.Max(rowH, tileImg.Height);

                int copyW = Math.Min(tileImg.Width, Math.Max(0, outW - curX));
                int copyH = Math.Min(tileImg.Height, Math.Max(0, outH - curY));
                for (int y = 0; y < copyH; y++)
                {
                    int srcOff = y * tileImg.Width * 4;
                    int dstOff = (((curY + y) * outW) + curX) * 4;
                    tileImg.RgbaPixels.AsSpan(srcOff, copyW * 4).CopyTo(dst.AsSpan(dstOff, copyW * 4));
                }
                if (tileImg.HasNonOpaqueAlpha) hasAlpha = true;
                curX += tileImg.Width;
            }
            curY += rowH;
        }

        stitched = new RgbaImage(outW, outH, dst, hasAlpha && RgbaImage.HasAnyNonOpaqueAlpha(dst, outW, outH));
        return true;
    }
}
