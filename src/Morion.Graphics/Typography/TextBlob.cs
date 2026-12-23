namespace Morion.Graphics.Typography;

/// <summary>不可變的預定位字形執行區段，供 <see cref="TextBlob"/> 重複繪製。</summary>
public sealed class TextBlobRun
{
    public TextBlobRun(
        RegisteredFontFace face,
        float fontSize,
        ushort[] glyphIds,
        PointF[] positions,
        bool synthBold = false,
        bool synthItalic = false,
        float[]? normalizedVarCoords = null)
    {
        ArgumentNullException.ThrowIfNull(face);
        ArgumentNullException.ThrowIfNull(glyphIds);
        ArgumentNullException.ThrowIfNull(positions);
        if (glyphIds.Length != positions.Length)
            throw new ArgumentException("GlyphIds and Positions must have matching lengths.");

        Face = face;
        FontSize = Math.Clamp(fontSize, 1f, 1024f);
        GlyphIds = glyphIds;
        Positions = positions;
        SynthBold = synthBold;
        SynthItalic = synthItalic;
        NormalizedVarCoords = normalizedVarCoords;
    }

    public RegisteredFontFace Face { get; }
    public float FontSize { get; }
    public ushort[] GlyphIds { get; }
    public PointF[] Positions { get; }
    public bool SynthBold { get; }
    public bool SynthItalic { get; }
    public float[]? NormalizedVarCoords { get; }
}

/// <summary>預編譯並快取精確字形座標的文字圖塊物件（對應 Skia <c>SKTextBlob</c>）。</summary>
public sealed class TextBlob
{
    public static readonly TextBlob Empty = new([], RectF.Empty);

    internal TextBlob(IReadOnlyList<TextBlobRun> runs, RectF bounds)
    {
        Runs = runs;
        Bounds = bounds;
    }

    public IReadOnlyList<TextBlobRun> Runs { get; }
    public RectF Bounds { get; }
    public bool IsEmpty => Runs.Count == 0;
}

/// <summary>建構 <see cref="TextBlob"/> 之漸進式組裝器。</summary>
public sealed class TextBlobBuilder
{
    private readonly List<TextBlobRun> _runs = [];

    public TextBlobBuilder AddPositionedRun(
        RegisteredFontFace face,
        float fontSize,
        ReadOnlySpan<ushort> glyphIds,
        ReadOnlySpan<PointF> positions,
        bool synthBold = false,
        bool synthItalic = false,
        float[]? normalizedVarCoords = null)
    {
        ArgumentNullException.ThrowIfNull(face);
        if (glyphIds.Length != positions.Length)
            throw new ArgumentException("GlyphIds and Positions must have matching lengths.");
        if (glyphIds.IsEmpty) return this;

        _runs.Add(new TextBlobRun(
            face,
            fontSize,
            glyphIds.ToArray(),
            positions.ToArray(),
            synthBold,
            synthItalic,
            normalizedVarCoords is { Length: > 0 } ? [.. normalizedVarCoords] : null));
        return this;
    }

    public TextBlobBuilder AddRun(
        RegisteredFontFace face,
        float fontSize,
        ReadOnlySpan<ushort> glyphIds,
        float originX = 0f,
        float originY = 0f,
        bool synthBold = false,
        bool synthItalic = false)
    {
        ArgumentNullException.ThrowIfNull(face);
        if (glyphIds.IsEmpty) return this;

        var positions = new PointF[glyphIds.Length];
        float penX = originX;
        for (int i = 0; i < glyphIds.Length; i++)
        {
            positions[i] = new PointF(penX, originY);
            penX += (face.Font.GetAdvanceWidth1000(glyphIds[i]) / 1000f) * fontSize;
        }
        return AddPositionedRun(face, fontSize, glyphIds, positions, synthBold, synthItalic);
    }

    public TextBlobBuilder AddString(
        ReadOnlySpan<char> text,
        in TextStyle style,
        float originX = 0f,
        float originY = 0f,
        FontRegistry? registry = null)
    {
        if (text.IsEmpty) return this;
        FontRegistry reg = registry ?? FontRegistry.Default;
        float fontSize = Math.Clamp(style.Size > 0f ? style.Size : 14f, 4f, 400f);

        float penX = originX;
        var curIds = new List<ushort>(text.Length);
        var curPos = new List<PointF>(text.Length);
        RegisteredFontFace? curFace = null;
        bool curBold = false, curItalic = false;

        void Flush()
        {
            if (curFace is not null && curIds.Count > 0)
            {
                AddPositionedRun(curFace, fontSize, [.. curIds], [.. curPos], curBold, curItalic);
                curIds.Clear();
                curPos.Clear();
            }
        }

        string s = text.ToString();
        foreach (System.Text.Rune rune in s.EnumerateRunes())
        {
            if (!reg.TryResolveGlyph(style.FontFamily, style.Weight, style.Italic, rune.Value,
                    out RegisteredFontFace? face, out ushort gid, out bool sBold, out bool sItalic))
            {
                continue;
            }
            if (curFace is not null && (!ReferenceEquals(curFace, face) || curBold != sBold || curItalic != sItalic))
            {
                Flush();
            }
            curFace = face;
            curBold = sBold;
            curItalic = sItalic;
            curIds.Add(gid);
            curPos.Add(new PointF(penX, originY));
            penX += (face.Font.GetAdvanceWidth1000(gid) / 1000f) * fontSize + style.LetterSpacing;
        }
        Flush();
        return this;
    }

    public TextBlob Build()
    {
        if (_runs.Count == 0) return TextBlob.Empty;

        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        var copied = new TextBlobRun[_runs.Count];
        for (int r = 0; r < _runs.Count; r++)
        {
            TextBlobRun run = _runs[r];
            copied[r] = run;
            float scale = run.FontSize / run.Face.Font.UnitsPerEm;
            float asc = MathF.Abs((run.Face.Font.Ascent1000 / 1000f) * run.FontSize);
            float desc = MathF.Abs((run.Face.Font.Descent1000 / 1000f) * run.FontSize);
            for (int i = 0; i < run.GlyphIds.Length; i++)
            {
                PointF p = run.Positions[i];
                float adv = (run.Face.Font.GetAdvanceWidth1000(run.GlyphIds[i]) / 1000f) * run.FontSize;
                minX = MathF.Min(minX, p.X);
                maxX = MathF.Max(maxX, p.X + adv);
                minY = MathF.Min(minY, p.Y - asc);
                maxY = MathF.Max(maxY, p.Y + desc);
            }
        }

        RectF bounds = minX < maxX && minY < maxY
            ? new RectF(minX, minY, maxX - minX, maxY - minY)
            : RectF.Empty;
        return new TextBlob(copied, bounds);
    }
}
