using System.Buffers.Binary;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Codecs.Psd;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views;
using Morion.Graphics.Views.WindowsDesktop;

namespace Morion.Graphics.DesktopSample;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        HardwareAccelerationBootstrap.Register();
        Av1CodecBootstrap.Register();
        HevcCodecBootstrap.Register();
        JxlCodecBootstrap.Register();
        DngCodecBootstrap.Register();
        PsdCodecBootstrap.Register();

        if (args.Any(a => string.Equals(a, "--verify", StringComparison.OrdinalIgnoreCase)))
            return RunStaSelfTest();

        if (args.Any(a => string.Equals(a, "--winforms", StringComparison.OrdinalIgnoreCase)))
        {
            System.Windows.Forms.Application.EnableVisualStyles();
            System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
            using var form = new WinFormsDemoForm();
            System.Windows.Forms.Application.Run(form);
            return 0;
        }

        bool autoDemo = args.Any(a => string.Equals(a, "--auto-demo", StringComparison.OrdinalIgnoreCase));
        var app = new System.Windows.Application();
        app.Run(new WpfDemoWindow(startAutoDemo: autoDemo));
        return 0;
    }

    private static int RunStaSelfTest()
    {
        string repoRoot = FindRepoRoot();
        byte[] avif10 = File.ReadAllBytes(Path.Combine(repoRoot, "tests", "Morion.Graphics.Tests", "Fixtures", "RealCodecs", "Av1", "aom_10bit_420.avif"));
        byte[] avis = File.ReadAllBytes(Path.Combine(repoRoot, "tests", "Morion.Graphics.Tests", "Fixtures", "RealCodecs", "Av1Anim", "aom_inter_alpha.avif"));

        // 構造 16x16 16-bit Rgba16161616 測試圖樣，於 (6, 5) 放置高對比標記點 (R=0xFF00, G=0x4000, B=0x1000, A=0xFFFF)
        byte[] px16 = new byte[16 * 16 * 8];
        for (int i = 0; i < 16 * 16; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(px16.AsSpan((i * 8) + 6, 2), 0xFFFF);
        }
        int markerOffset = ((5 * 16) + 6) * 8;
        BinaryPrimitives.WriteUInt16LittleEndian(px16.AsSpan(markerOffset, 2), 0xFF00);
        BinaryPrimitives.WriteUInt16LittleEndian(px16.AsSpan(markerOffset + 2, 2), 0x4000);
        BinaryPrimitives.WriteUInt16LittleEndian(px16.AsSpan(markerOffset + 4, 2), 0x1000);
        var info16 = new PixmapInfo(16, 16, Morion.Graphics.Imaging.PixelFormat.Rgba16161616, AlphaType.Opaque, ColorSpace.Srgb);

        // 1. 實機 STA 驗證 WPF 多視窗 (主視窗 3 控件 + 2 個獨立浮動放大鏡視窗 + 第 2 個獨立 WPF 主視窗 = 8 個並行 MorionWpfView)
        using var wpfWin1 = new WpfDemoWindow();
        using var wpfWin2 = new WpfDemoWindow();
        wpfWin1.EnableCanvasOverlayLoupe = true;
        wpfWin1.View.IsAnimating = false;
        wpfWin2.View.IsAnimating = false;

        using WpfFloatingLoupeWindow floatLoupe1 = wpfWin1.SpawnFloatingLoupeWindow(initialZoom: 12, showWindow: false);
        using WpfFloatingLoupeWindow floatLoupe2 = wpfWin1.SpawnFloatingLoupeWindow(initialZoom: 24, showWindow: false);

        RenderWpfElement((UIElement)wpfWin1.Content, 960, 600);
        RenderWpfElement((UIElement)wpfWin2.Content, 800, 500);
        RenderWpfElement((UIElement)floatLoupe1.Content, 320, 320);
        RenderWpfElement((UIElement)floatLoupe2.Content, 320, 320);

        wpfWin1.SyncAllDependentViews();
        RenderWpfElement((UIElement)wpfWin1.Content, 960, 600);

        if (wpfWin1.View.FrameCount < 1 || wpfWin1.LoupeView.FrameCount < 1 || wpfWin1.MinimapView.FrameCount < 1 || wpfWin2.View.FrameCount < 1)
            throw new InvalidOperationException("WPF multi-window / multi-control concurrent render failed.");

        if (floatLoupe1.LoupeView.FrameCount < 1 || floatLoupe2.LoupeView.FrameCount < 1 || floatLoupe1.LastSample.ZoomFactor != 12 || floatLoupe2.LastSample.ZoomFactor != 24)
            throw new InvalidOperationException("WPF multi-window floating loupe synchronization failed.");

        // 驗證直呈 16-bit 圖樣不會被 OnRender (PaintSurface) 覆蓋，且放大鏡可精準鎖定 (6, 5) 標記點
        wpfWin1.View.PresentPixmap(px16, in info16);
        RenderWpfElement(wpfWin1.View, 320, 200); // 觸發 OnRender 確保 IsDirectPixmapActive 保留直呈幀
        if (!wpfWin1.View.TryCaptureSnapshot(out RgbaImage? wpfDirectSnap) || wpfDirectSnap is null || wpfDirectSnap.Width != 16)
            throw new InvalidOperationException("WPF direct 16-bit pixmap was overwritten by OnRender.");

        var loupeOpts = new MorionPixelLoupeOptions(ZoomFactor: 16, ShowPixelGrid: true, ShowCrosshair: true);
        if (!wpfWin1.LoupeView.TryPresentLoupeFrom(wpfWin1.View.Controller, new PointI(6, 5), in loupeOpts, out MorionLoupeSample markerSample) ||
            markerSample.CenterColor.R < 250 || markerSample.CenterColor.G is < 60 or > 68)
        {
            throw new InvalidOperationException($"WPF regional loupe sample mismatch at (6,5): {markerSample.CenterColor.ToHexRgba()}");
        }

        if (!wpfWin1.View.TryDisplayImage(avif10, out PixmapInfo wpfAvifInfo, out string? wpfErr) || wpfAvifInfo.Width != 64)
            throw new InvalidOperationException($"WPF 10-bit AVIF TryDisplayImage failed: {wpfErr}");

        // 2. 實機 STA 驗證 WinForms 多視窗 (2 個獨立 Form x 雙控件 SplitContainer = 4 個並行 MorionWinFormsView) + 跨視窗同步放大
        using var wfForm1 = new WinFormsDemoForm();
        using var wfForm2 = new WinFormsDemoForm();
        wfForm1.View.IsAnimating = false;
        wfForm2.View.IsAnimating = false;
        _ = wfForm1.Handle; _ = wfForm1.View.Handle; _ = wfForm1.LoupeView.Handle;
        _ = wfForm2.Handle; _ = wfForm2.View.Handle; _ = wfForm2.LoupeView.Handle;

        using (var bmp1 = new System.Drawing.Bitmap(Math.Max(1, wfForm1.View.Width), Math.Max(1, wfForm1.View.Height)))
            wfForm1.View.DrawToBitmap(bmp1, new System.Drawing.Rectangle(0, 0, bmp1.Width, bmp1.Height));
        using (var bmp2 = new System.Drawing.Bitmap(Math.Max(1, wfForm2.View.Width), Math.Max(1, wfForm2.View.Height)))
            wfForm2.View.DrawToBitmap(bmp2, new System.Drawing.Rectangle(0, 0, bmp2.Width, bmp2.Height));

        if (!wfForm1.SyncLocalLoupe() || !wfForm2.SyncExternalLoupe(wpfWin1.View.Controller, new PointF(120f, 80f)))
            throw new InvalidOperationException("WinForms local / cross-window regional loupe sync failed.");
        using (var lBmp = new System.Drawing.Bitmap(Math.Max(1, wfForm1.LoupeView.Width), Math.Max(1, wfForm1.LoupeView.Height)))
            wfForm1.LoupeView.DrawToBitmap(lBmp, new System.Drawing.Rectangle(0, 0, lBmp.Width, lBmp.Height));

        if (!wfForm1.View.TryDisplayImage(avif10, out PixmapInfo wfInfo, out string? wfErr) || wfInfo.Width != 64)
            throw new InvalidOperationException($"WinForms 10-bit AVIF TryDisplayImage failed: {wfErr}");

        if (!ImageCodec.TryOpenAnimation(avis, out IAnimatedImageDecoder? anim, out _) || anim is null)
            throw new InvalidOperationException("AVIS OpenAnimation failed.");
        using (anim)
        {
            if (!wfForm1.View.TryDisplayNextAnimationFrame(anim, out _))
                throw new InvalidOperationException("WinForms AVIS animation frame display failed.");
        }

        Console.WriteLine(
            $"[PASS] Multi-Window & Multi-Control & Loupe STA Verification — " +
            $"WPF(4 Windows / 8 Views, Loupe1={floatLoupe1.LastSample.ZoomFactor}x, Loupe2={floatLoupe2.LastSample.ZoomFactor}x, Marker={markerSample.CenterColor.ToHexRgba()}) | " +
            $"WinForms(2 Forms / 4 Views, CrossWindowLoupe={wfForm2.LastLoupeSample.ZoomFactor}x) | 10-bit AVIF / 16-bit Direct Retention OK");
        return 0;
    }

    private static void RenderWpfElement(UIElement element, int width, int height)
    {
        element.Measure(new System.Windows.Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(element);
    }

    internal static string FindRepoRoot()
    {
        DirectoryInfo? d = new(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "MorionGraphics.sln")))
            d = d.Parent;
        return d?.FullName ?? Environment.CurrentDirectory;
    }
}
