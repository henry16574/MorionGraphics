using System.Diagnostics;
using System.Windows.Threading;
using Morion.Graphics.Codecs.Psd;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views;

namespace Morion.Graphics.DesktopSample;

/// <summary>
/// 自動化全功能即時演示控制器（無阻塞 30 Hz <see cref="DispatcherTimer"/> 驅動 9 階段展示流程）。
/// </summary>
internal sealed class AutoDemoController : IDisposable
{
    private const double Stage1End = 4.5;
    private const double Stage2End = 8.5;
    private const double Stage3End = 12.0;
    private const double Stage4End = 16.5;
    private const double Stage5End = 21.0;
    private const double Stage6End = 27.0;
    private const double Stage7End = 31.5;
    private const double Stage8End = 35.5;

    private readonly WpfDemoWindow _owner;
    private readonly DispatcherTimer _timer;
    private readonly string _repoRoot;
    private readonly List<(string Label, byte[] Bytes)> _nextGenSamples = [];

    private long _startTicks;
    private int _stage;
    private int _subStep;
    private int _lastAnimTickBucket;
    private bool _running;
    private bool _disposed;

    private WpfFloatingLoupeWindow? _loupe1;
    private WpfFloatingLoupeWindow? _loupe2;
    private WinFormsDemoForm? _winForms;

    private byte[]? _layeredPsdBytes;
    private PsdDocumentInfo? _layeredPsdInfo;
    private Pixmap? _extractedLayerPixmap;

    private IAnimatedImageDecoder? _animDecoder;
    private int _animDelayMs;
    private long _nextAnimFrameTicks;

    public bool IsRunning => _running;

    public AutoDemoController(WpfDemoWindow owner)
    {
        _owner = owner;
        _repoRoot = Program.FindRepoRoot();
        _timer = new DispatcherTimer(DispatcherPriority.Normal, owner.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _timer.Tick += OnTick;
        LoadShowcaseSamples();
    }

    public void Start()
    {
        if (_disposed) return;
        StopActiveMedia();
        _stage = 0;
        _subStep = 0;
        _lastAnimTickBucket = -1;
        _startTicks = Stopwatch.GetTimestamp();
        _running = true;

        _owner.SetDemoButtonText("停止自動演示");
        _owner.View.ResumeCanvasRendering();
        _owner.View.UseHardware = true;
        _owner.View.IsAnimating = true;
        _owner.SetOverlayLoupeChecked(false);
        _owner.SetDemoZoom(1.0f);
        _owner.SetDockedLoupeZoom(10);
        _owner.SetDemoBanner("[1/9] 準備開始全功能自動演示...");
        _timer.Start();
    }

    public void Stop(string? finalBanner = null)
    {
        _timer.Stop();
        _running = false;
        StopActiveMedia();
        _owner.SetDemoButtonText("自動演示全部功能");
        _owner.SetDemoBanner(finalBanner);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || !_running) return;
        double elapsed = Stopwatch.GetElapsedTime(_startTicks).TotalSeconds;
        float lw = MathF.Max(120f, _owner.View.LogicalWidth);
        float lh = MathF.Max(120f, _owner.View.LogicalHeight);

        if (elapsed < Stage1End)
        {
            RunStage1GpuRippleAndZoom(elapsed, lw, lh);
        }
        else if (elapsed < Stage2End)
        {
            RunStage2InCanvasOverlayLoupe(elapsed - Stage1End, lw, lh);
        }
        else if (elapsed < Stage3End)
        {
            RunStage3CpuGpuHotSwitch(elapsed - Stage2End, lw, lh);
        }
        else if (elapsed < Stage4End)
        {
            RunStage4FloatingLoupeWindows(elapsed - Stage3End, lw, lh);
        }
        else if (elapsed < Stage5End)
        {
            RunStage5CrossFrameworkWinForms(elapsed - Stage4End, lw, lh);
        }
        else if (elapsed < Stage6End)
        {
            RunStage6NextGenHighBitDepth(elapsed - Stage5End, lw, lh);
        }
        else if (elapsed < Stage7End)
        {
            RunStage7LayeredPsd(elapsed - Stage6End, lw, lh);
        }
        else if (elapsed < Stage8End)
        {
            RunStage8StreamingAnimation(elapsed - Stage7End, lw, lh);
        }
        else
        {
            FinishShowcase(lw, lh);
        }
    }

    private void RunStage1GpuRippleAndZoom(double t, float lw, float lh)
    {
        if (_stage != 1)
        {
            _stage = 1;
            _subStep = 0;
            _owner.View.ResumeCanvasRendering();
            _owner.View.UseHardware = true;
            _owner.View.IsAnimating = true;
            _owner.SetOverlayLoupeChecked(false);
            _owner.SetDemoBanner("[1/9] GPU Direct2D 60 FPS 動畫、縮放與水波紋互動");
        }

        PointF pt = FigureEightPoint(t * 1.4, lw, lh, 0.28f, 0.22f);
        bool ripple = false;
        if (_subStep == 0 && t >= 0.4) { _subStep = 1; ripple = true; }
        else if (_subStep == 1 && t >= 2.1) { _subStep = 2; ripple = true; }
        else if (_subStep == 2 && t >= 3.4) { _subStep = 3; ripple = true; }

        float zoom = 1.0f + (0.28f * MathF.Sin((float)(t * 1.6)));
        _owner.SetDemoZoom(zoom);
        _owner.SetDemoCursor(pt, triggerRipple: ripple);
    }

    private void RunStage2InCanvasOverlayLoupe(double t, float lw, float lh)
    {
        if (_stage != 2)
        {
            _stage = 2;
            _subStep = 0;
            _owner.SetDemoZoom(1.0f);
            _owner.SetOverlayLoupeChecked(true);
            _owner.SetDockedLoupeZoom(12);
            _owner.SetDemoBanner("[2/9] 畫布內浮動放大鏡疊層 (MorionPixelLoupe.DrawCanvasOverlay)");
        }

        PointF pt = t < 1.8
            ? new PointF(40f + ((float)(t / 1.8) * MathF.Min(360f, lw * 0.55f)), 44f)
            : FigureEightPoint((t - 1.8) * 1.6, lw, lh, 0.26f, 0.20f);
        _owner.SetDemoCursor(pt, triggerRipple: false);
    }

    private void RunStage3CpuGpuHotSwitch(double t, float lw, float lh)
    {
        if (_stage != 3)
        {
            _stage = 3;
            _subStep = 0;
            _owner.SetOverlayLoupeChecked(false);
            _owner.View.UseHardware = false;
            _owner.SetDemoBanner("[3/9] CPU Software 後端即時熱切換（點擊水波紋持續運作）");
            _owner.SetDemoCursor(new PointF(lw * 0.45f, lh * 0.55f), triggerRipple: true);
            return;
        }

        if (_subStep == 0 && t >= 1.8)
        {
            _subStep = 1;
            _owner.View.UseHardware = true;
            _owner.SetDemoBanner("[3/9] 已無縫切回 GPU Direct2D 硬體加速後端");
            _owner.SetDemoCursor(new PointF(lw * 0.55f, lh * 0.52f), triggerRipple: true);
            return;
        }

        _owner.SetDemoCursor(FigureEightPoint(t * 1.7, lw, lh, 0.22f, 0.18f));
    }

    private void RunStage4FloatingLoupeWindows(double t, float lw, float lh)
    {
        if (_stage != 4)
        {
            _stage = 4;
            _subStep = 0;
            if (_loupe1 is null || !_loupe1.IsLoaded) _loupe1 = _owner.SpawnFloatingLoupeWindow(initialZoom: 12);
            if (_loupe2 is null || !_loupe2.IsLoaded) _loupe2 = _owner.SpawnFloatingLoupeWindow(initialZoom: 24);
            _owner.PositionDemoWindows(_loupe1, _loupe2, _winForms);
            _owner.SetDemoBanner("[4/9] 多視窗獨立放大鏡同步 (WPF 主視窗 3 控件 + 12x / 24x 浮動視窗)");
        }

        bool ripple = false;
        if (_subStep == 0 && t >= 1.6) { _subStep = 1; ripple = true; }
        _owner.SetDemoCursor(FigureEightPoint(t * 1.5, lw, lh, 0.26f, 0.21f), triggerRipple: ripple);
    }

    private void RunStage5CrossFrameworkWinForms(double t, float lw, float lh)
    {
        if (_stage != 5)
        {
            _stage = 5;
            _subStep = 0;
            if (_winForms is null || _winForms.IsDisposed) _winForms = _owner.SpawnLinkedWinFormsWindow();
            _owner.PositionDemoWindows(_loupe1, _loupe2, _winForms);
            _owner.SetDemoBanner("[5/9] 跨框架即時連動：WPF 主畫布 → WinForms 雙控件視窗放大鏡");
        }

        bool ripple = false;
        if (_subStep == 0 && t >= 1.8) { _subStep = 1; ripple = true; }
        _owner.SetDemoCursor(FigureEightPoint(t * 1.5, lw, lh, 0.27f, 0.20f), triggerRipple: ripple);
    }

    private void RunStage6NextGenHighBitDepth(double t, float lw, float lh)
    {
        if (_stage != 6)
        {
            _stage = 6;
            _subStep = -1;
            _owner.SetDockedLoupeZoom(8);
        }

        if (_nextGenSamples.Count == 0)
        {
            _owner.SetDemoBanner("[6/9] 略過：找不到 artifacts/showcase 次世代範例圖檔");
            return;
        }

        double perSample = 6.0 / _nextGenSamples.Count;
        int idx = Math.Clamp((int)(t / perSample), 0, _nextGenSamples.Count - 1);
        if (idx != _subStep)
        {
            _subStep = idx;
            (string label, byte[] bytes) = _nextGenSamples[idx];
            bool ok = _owner.DisplayDemoEncodedImage(label, bytes);
            _owner.SetDemoBanner(ok
                ? $"[6/9] 零配置高色深直呈：{label} ({idx + 1}/{_nextGenSamples.Count})"
                : $"[6/9] 無法解碼 {label}");
        }

        double localT = t - (idx * perSample);
        float px = lw * (0.28f + (0.44f * (float)(localT / perSample)));
        float py = lh * (0.42f + (0.14f * MathF.Sin((float)(localT * 3.0))));
        _owner.SetDemoCursor(new PointF(px, py));
    }

    private void RunStage7LayeredPsd(double t, float lw, float lh)
    {
        if (_stage != 7)
        {
            _stage = 7;
            _subStep = 0;
            EnsureLayeredPsdCreated();
            if (_layeredPsdBytes is not null)
            {
                string layerSummary = _layeredPsdInfo is not null
                    ? $"{_layeredPsdInfo.Layers.Count} 圖層（{string.Join(" / ", _layeredPsdInfo.Layers.Select(l => l.Name))}）"
                    : "多圖層";
                _owner.DisplayDemoEncodedImage($"多圖層 PSD 合成 ({layerSummary})", _layeredPsdBytes);
                _owner.SetDemoBanner($"[7/9] Adobe PSD 編解碼與檢視：{layerSummary}");
            }
        }

        if (_subStep == 0 && t >= 2.2)
        {
            _subStep = 1;
            if (_extractedLayerPixmap is not null)
            {
                _owner.DisplayDemoPixmap("PSD 單獨抽離圖層 #1", _extractedLayerPixmap);
                _owner.SetDemoBanner("[7/9] PSD 單圖層高精度抽離 (TryDecodeLayerPixmap → 圖層 #1 幾何層)");
            }
        }

        _owner.SetDemoCursor(FigureEightPoint(t * 1.4, lw, lh, 0.25f, 0.22f));
    }

    private void RunStage8StreamingAnimation(double t, float lw, float lh)
    {
        if (_stage != 8)
        {
            _stage = 8;
            _subStep = 0;
            _lastAnimTickBucket = -1;
            StartStreamingAnimationFixture();
            _owner.SetDemoBanner("[8/9] 純託管 AVIS 動圖零配置串流播放 (TryDisplayNextAnimationFrame)");
        }

        if (_animDecoder is not null)
        {
            long now = Stopwatch.GetTimestamp();
            if (now >= _nextAnimFrameTicks)
            {
                _owner.View.IsAnimating = false;
                if (_owner.View.TryDisplayNextAnimationFrame(_animDecoder, out int delayMs))
                {
                    _animDelayMs = Math.Clamp(delayMs <= 0 ? 120 : delayMs, 60, 400);
                    _nextAnimFrameTicks = now + (long)(_animDelayMs * (Stopwatch.Frequency / 1000.0));
                    _owner.SyncAllDependentViews();
                }
                else
                {
                    StartStreamingAnimationFixture();
                }
            }
        }

        int bucket = (int)(t * 10);
        if (bucket != _lastAnimTickBucket)
        {
            _lastAnimTickBucket = bucket;
            _owner.SetDemoCursor(FigureEightPoint(t * 1.2, lw, lh, 0.22f, 0.18f));
        }
    }

    private void FinishShowcase(float lw, float lh)
    {
        StopActiveMedia();
        _owner.View.ResumeCanvasRendering();
        _owner.View.UseHardware = true;
        _owner.View.IsAnimating = true;
        _owner.SetOverlayLoupeChecked(false);
        _owner.SetDemoZoom(1.0f);
        _owner.SetDockedLoupeZoom(10);
        _owner.SetDemoCursor(new PointF(lw * 0.5f, lh * 0.52f), triggerRipple: true);
        Stop("✓ [9/9] 自動演示完成 — 所有視窗皆保持開啟，可自由互動或再按「自動演示全部功能」重播");
    }

    private void LoadShowcaseSamples()
    {
        string showcaseDir = Path.Combine(_repoRoot, "artifacts", "showcase");
        ReadOptionalSample(showcaseDir, "morion_gpu.avif", "10-bit AVIF (morion_gpu.avif)");
        ReadOptionalSample(showcaseDir, "morion_gpu.heic", "HEVC / HEIF (morion_gpu.heic)");
        ReadOptionalSample(showcaseDir, "morion_gpu_vardct.jxl", "JPEG XL VarDCT (morion_gpu_vardct.jxl)");
        ReadOptionalSample(showcaseDir, "morion_gpu.dng", "16-bit DNG RAW (morion_gpu.dng)");
    }

    private void ReadOptionalSample(string dir, string fileName, string label)
    {
        string path = Path.Combine(dir, fileName);
        if (File.Exists(path))
            _nextGenSamples.Add((label, File.ReadAllBytes(path)));
    }

    private void EnsureLayeredPsdCreated()
    {
        if (_layeredPsdBytes is not null) return;
        const int w = 256, h = 192;
        var bg = Pixmap.Allocate(new PixmapInfo(w, h, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = ((y * w) + x) * 4;
                bg.Span[i] = (byte)(20 + (x * 160 / w));
                bg.Span[i + 1] = (byte)(30 + (y * 150 / h));
                bg.Span[i + 2] = (byte)(90 + (((x + y) * 140) / (w + h)));
                bg.Span[i + 3] = 255;
            }
        }

        var geo = Pixmap.Allocate(new PixmapInfo(140, 120, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        for (int y = 0; y < 120; y++)
        {
            for (int x = 0; x < 140; x++)
            {
                float dx = x - 70f, dy = y - 60f;
                float d = MathF.Sqrt((dx * dx) + (dy * dy));
                int i = ((y * 140) + x) * 4;
                if (d < 48f)
                {
                    geo.Span[i] = 255;
                    geo.Span[i + 1] = (byte)(120 + (y * 110 / 120));
                    geo.Span[i + 2] = 48;
                    geo.Span[i + 3] = 230;
                }
                else if (d < 56f)
                {
                    geo.Span[i] = 60;
                    geo.Span[i + 1] = 230;
                    geo.Span[i + 2] = 255;
                    geo.Span[i + 3] = 255;
                }
            }
        }

        var marker = Pixmap.Allocate(new PixmapInfo(56, 56, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        for (int y = 0; y < 56; y++)
        {
            for (int x = 0; x < 56; x++)
            {
                bool cross = Math.Abs(x - 28) <= 3 || Math.Abs(y - 28) <= 3;
                bool frame = x < 4 || x >= 52 || y < 4 || y >= 52;
                int i = ((y * 56) + x) * 4;
                if (cross || frame)
                {
                    marker.Span[i] = 255;
                    marker.Span[i + 1] = 240;
                    marker.Span[i + 2] = 64;
                    marker.Span[i + 3] = 255;
                }
            }
        }

        _layeredPsdBytes = PsdCodec.EncodeLayered(w, h, [
            new PsdLayerInput("背景漸層層", bg),
            new PsdLayerInput("幾何圖層 🎨", geo, Left: 58, Top: 36, BlendMode: PsdBlendMode.Normal),
            new PsdLayerInput("高對比標記層", marker, Left: 100, Top: 68, BlendMode: PsdBlendMode.Screen)
        ]);
        _ = PsdCodec.TryReadDocumentInfo(_layeredPsdBytes, out _layeredPsdInfo, out _);
        _ = PsdCodec.TryDecodeLayerPixmap(_layeredPsdBytes, layerIndex: 1, out _extractedLayerPixmap, out _, out _);
    }

    private void StartStreamingAnimationFixture()
    {
        _animDecoder?.Dispose();
        _animDecoder = null;
        string avisPath = Path.Combine(_repoRoot, "tests", "Morion.Graphics.Tests", "Fixtures", "RealCodecs", "Av1Anim", "aom_inter_alpha.avif");
        if (!File.Exists(avisPath)) return;
        byte[] avisBytes = File.ReadAllBytes(avisPath);
        if (ImageCodec.TryOpenAnimation(avisBytes, out IAnimatedImageDecoder? dec, out _) && dec is not null)
        {
            _animDecoder = dec;
            _nextAnimFrameTicks = 0;
        }
    }

    private void StopActiveMedia()
    {
        _animDecoder?.Dispose();
        _animDecoder = null;
    }

    private static PointF FigureEightPoint(double phase, float lw, float lh, float rxFrac, float ryFrac)
    {
        float cx = lw * 0.5f;
        float cy = (lh * 0.5f) + 22f;
        float x = cx + (MathF.Sin((float)phase) * lw * rxFrac);
        float y = cy + (MathF.Sin((float)(phase * 2.0)) * lh * ryFrac);
        return new PointF(Math.Clamp(x, 24f, lw - 24f), Math.Clamp(y, 82f, lh - 24f));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _running = false;
        StopActiveMedia();
        _extractedLayerPixmap = null;
    }
}
