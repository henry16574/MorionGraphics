namespace Morion.Graphics.Showcase;

internal static class Program
{
    public static int Main(string[] args)
    {
        string outDir = args.Length >= 1 && !string.IsNullOrWhiteSpace(args[0])
            ? args[0]
            : Path.Combine(Environment.CurrentDirectory, "artifacts", "showcase");

        Directory.CreateDirectory(outDir);

        StudioShowcaseRenderer.RenderAll(outDir);
        TypographyShowcaseRenderer.Render(Path.Combine(outDir, "typography.png"));
        SkiaParityShowcaseRenderer.RenderAll(outDir);
        return 0;
    }
}
