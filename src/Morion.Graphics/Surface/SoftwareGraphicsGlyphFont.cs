namespace Morion.Graphics.Surface;

internal static class SoftwareGraphicsGlyphFont
{
    private static ulong Rows(byte r0, byte r1, byte r2, byte r3, byte r4, byte r5, byte r6) =>
        ((r0 & 0x1Ful) << 30) |
        ((r1 & 0x1Ful) << 25) |
        ((r2 & 0x1Ful) << 20) |
        ((r3 & 0x1Ful) << 15) |
        ((r4 & 0x1Ful) << 10) |
        ((r5 & 0x1Ful) << 5) |
        (r6 & 0x1Ful);

    public static void DrawText(
        byte[] buffer,
        int width,
        int height,
        ReadOnlySpan<char> text,
        RectF bounds,
        Color color,
        float fontSize,
        TextAlign align,
        RectF clip)
    {
        if (text.IsEmpty || color.A == 0 || bounds.IsEmpty) return;

        float scale = Math.Max(1f, fontSize / 7.5f);
        float adv = 6f * scale;
        float glyphH = 7f * scale;
        float totalW = text.Length * adv;

        float startX = align switch
        {
            TextAlign.Center => bounds.X + MathF.Max(0f, (bounds.Width - totalW) * 0.5f),
            TextAlign.Right => bounds.Right - totalW,
            _ => bounds.X
        };
        float startY = bounds.Y + MathF.Max(0f, (bounds.Height - glyphH) * 0.5f);

        for (int idx = 0; idx < text.Length; idx++)
        {
            char ch = text[idx];
            if (ch == ' ') continue;

            ulong bits = GetGlyphBits(ch);
            float gx = startX + (idx * adv);
            for (int r = 0; r < 7; r++)
            {
                int rowBits = (int)((bits >> (30 - (r * 5))) & 0x1Fu);
                if (rowBits == 0) continue;

                int py0 = (int)MathF.Round(startY + (r * scale));
                int py1 = Math.Max(py0 + 1, (int)MathF.Round(startY + ((r + 1) * scale)));

                for (int c = 0; c < 5; c++)
                {
                    if (((rowBits >> (4 - c)) & 1) == 0) continue;

                    int px0 = (int)MathF.Round(gx + (c * scale));
                    int px1 = Math.Max(px0 + 1, (int)MathF.Round(gx + ((c + 1) * scale)));
                    for (int py = py0; py < py1; py++)
                    {
                        if ((uint)py >= (uint)height) continue;
                        for (int px = px0; px < px1; px++)
                        {
                            if ((uint)px < (uint)width && clip.Contains(px + 0.5f, py + 0.5f))
                            {
                                SoftwareGraphicsRasterizer.BlendPixel(buffer, ((py * width) + px) * 4, color);
                            }
                        }
                    }
                }
            }
        }
    }

    private static ulong GetGlyphBits(char ch) => char.ToUpperInvariant(ch) switch
    {
        'A' => Rows(0b01110, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001),
        'B' => Rows(0b11110, 0b10001, 0b10001, 0b11110, 0b10001, 0b10001, 0b11110),
        'C' => Rows(0b01110, 0b10001, 0b10000, 0b10000, 0b10000, 0b10001, 0b01110),
        'D' => Rows(0b11110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b11110),
        'E' => Rows(0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b11111),
        'F' => Rows(0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b10000),
        'G' => Rows(0b01110, 0b10001, 0b10000, 0b10111, 0b10001, 0b10001, 0b01111),
        'H' => Rows(0b10001, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001),
        'I' => Rows(0b01110, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110),
        'J' => Rows(0b00111, 0b00010, 0b00010, 0b00010, 0b10010, 0b10010, 0b01100),
        'K' => Rows(0b10001, 0b10010, 0b10100, 0b11000, 0b10100, 0b10010, 0b10001),
        'L' => Rows(0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b11111),
        'M' => Rows(0b10001, 0b11011, 0b10101, 0b10101, 0b10001, 0b10001, 0b10001),
        'N' => Rows(0b10001, 0b11001, 0b10101, 0b10011, 0b10001, 0b10001, 0b10001),
        'O' => Rows(0b01110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110),
        'P' => Rows(0b11110, 0b10001, 0b10001, 0b11110, 0b10000, 0b10000, 0b10000),
        'Q' => Rows(0b01110, 0b10001, 0b10001, 0b10001, 0b10101, 0b10010, 0b01101),
        'R' => Rows(0b11110, 0b10001, 0b10001, 0b11110, 0b10100, 0b10010, 0b10001),
        'S' => Rows(0b01111, 0b10000, 0b10000, 0b01110, 0b00001, 0b00001, 0b11110),
        'T' => Rows(0b11111, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100),
        'U' => Rows(0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110),
        'V' => Rows(0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01010, 0b00100),
        'W' => Rows(0b10001, 0b10001, 0b10001, 0b10101, 0b10101, 0b11011, 0b10001),
        'X' => Rows(0b10001, 0b10001, 0b01010, 0b00100, 0b01010, 0b10001, 0b10001),
        'Y' => Rows(0b10001, 0b10001, 0b01010, 0b00100, 0b00100, 0b00100, 0b00100),
        'Z' => Rows(0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b10000, 0b11111),
        '0' => Rows(0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110),
        '1' => Rows(0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110),
        '2' => Rows(0b01110, 0b10001, 0b00001, 0b00110, 0b01000, 0b10000, 0b11111),
        '3' => Rows(0b11110, 0b00001, 0b00001, 0b01110, 0b00001, 0b00001, 0b11110),
        '4' => Rows(0b00010, 0b00110, 0b01010, 0b10010, 0b11111, 0b00010, 0b00010),
        '5' => Rows(0b11111, 0b10000, 0b11110, 0b00001, 0b00001, 0b10001, 0b01110),
        '6' => Rows(0b01110, 0b10000, 0b10000, 0b11110, 0b10001, 0b10001, 0b01110),
        '7' => Rows(0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b01000, 0b01000),
        '8' => Rows(0b01110, 0b10001, 0b10001, 0b01110, 0b10001, 0b10001, 0b01110),
        '9' => Rows(0b01110, 0b10001, 0b10001, 0b01111, 0b00001, 0b00001, 0b01110),
        '.' => Rows(0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b01100, 0b01100),
        ',' => Rows(0b00000, 0b00000, 0b00000, 0b00000, 0b00110, 0b00100, 0b01000),
        ':' => Rows(0b00000, 0b01100, 0b01100, 0b00000, 0b01100, 0b01100, 0b00000),
        '-' => Rows(0b00000, 0b00000, 0b00000, 0b11111, 0b00000, 0b00000, 0b00000),
        '+' => Rows(0b00000, 0b00100, 0b00100, 0b11111, 0b00100, 0b00100, 0b00000),
        '/' => Rows(0b00001, 0b00010, 0b00010, 0b00100, 0b01000, 0b01000, 0b10000),
        '(' => Rows(0b00010, 0b00100, 0b01000, 0b01000, 0b01000, 0b00100, 0b00010),
        ')' => Rows(0b01000, 0b00100, 0b00010, 0b00010, 0b00010, 0b00100, 0b01000),
        '[' => Rows(0b01110, 0b01000, 0b01000, 0b01000, 0b01000, 0b01000, 0b01110),
        ']' => Rows(0b01110, 0b00010, 0b00010, 0b00010, 0b00010, 0b00010, 0b01110),
        '%' => Rows(0b11001, 0b11010, 0b00010, 0b00100, 0b01000, 0b01011, 0b10011),
        '!' => Rows(0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00000, 0b00100),
        '=' => Rows(0b00000, 0b00000, 0b11111, 0b00000, 0b11111, 0b00000, 0b00000),
        '_' => Rows(0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b11111),
        '#' => Rows(0b01010, 0b01010, 0b11111, 0b01010, 0b11111, 0b01010, 0b01010),
        '@' => Rows(0b01110, 0b10001, 0b10111, 0b10101, 0b10111, 0b10000, 0b01110),
        '&' => Rows(0b01100, 0b10010, 0b10100, 0b01000, 0b10101, 0b10010, 0b01101),
        '*' => Rows(0b00100, 0b10101, 0b01110, 0b11111, 0b01110, 0b10101, 0b00100),
        '$' => Rows(0b00100, 0b01111, 0b10100, 0b01110, 0b00101, 0b11110, 0b00100),
        '?' => Rows(0b01110, 0b10001, 0b00001, 0b00110, 0b00100, 0b00000, 0b00100),
        '<' => Rows(0b00010, 0b00100, 0b01000, 0b10000, 0b01000, 0b00100, 0b00010),
        '>' => Rows(0b01000, 0b00100, 0b00010, 0b00001, 0b00010, 0b00100, 0b01000),
        '|' => Rows(0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100),
        _ => Rows(0b01110, 0b10001, 0b00010, 0b00100, 0b00000, 0b00100, 0b00100)
    };
}
