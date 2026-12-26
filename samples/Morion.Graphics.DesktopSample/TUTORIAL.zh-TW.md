# Morion.Graphics 桌面 UI 控制項實戰教學（WPF / WinForms / WinUI 3 / 多視窗局部放大）

本教學對應可執行互動範例專案 `samples/Morion.Graphics.DesktopSample`，涵蓋 **WPF (`MorionWpfView`)**、**WinForms (`MorionWinFormsView`)** 與 **WinUI 3 (`MorionWinUiView` + `SwapChainPanel`)** 的零配置繪圖、多視窗與多控件並行同步、局部像素放大鏡（`MorionPixelLoupe`）、Per-Monitor DPI 邏輯輸入、10/12/16-bit 靜態影像直出與串流動畫/影片播放。

## 1. 快速執行互動範例

於專案根目錄 `<repo-root>` 執行：

```powershell
# 啟動 WPF 三控件並排視窗（工具列可一鍵多開獨立放大鏡視窗，或開啟同步 WinForms 雙控件視窗）
dotnet run --project samples/Morion.Graphics.DesktopSample -c Release

# 直接啟動 WinForms 雙控件分割（主畫布 + 局部放大鏡）示範視窗
dotnet run --project samples/Morion.Graphics.DesktopSample -c Release -- --winforms

# 執行無頭 STA 自動驗證（4 個 WPF 視窗 / 8 控件 + 2 個 WinForms 視窗 / 4 控件 + 10/16-bit 直呈與放大）
dotnet run --project samples/Morion.Graphics.DesktopSample -c Release -- --verify
```

## 2. 專案參考與啟動初始化

| UI 框架 | 目標框架 (TFM) | 必選專案 / 套件 | 核心控制項型別 |
| :--- | :--- | :--- | :--- |
| **WPF** | `net10.0-windows` (`UseWPF=true`) | `Morion.Graphics.Views.WindowsDesktop` | `MorionWpfView` |
| **WinForms** | `net10.0-windows` (`UseWindowsForms=true`) | `Morion.Graphics.Views.WindowsDesktop` | `MorionWinFormsView` |
| **WinUI 3** | `net10.0-windows10.0.19041.0` (`UseWinUI=true`) | `Morion.Graphics.Views.Native`（支援 NativeAOT） | `MorionWinUiView` |

在應用程式啟動點（`Program.Main` 或 `App.OnStartup` / `OnLaunched`）註冊硬體後端與次世代編解碼器：

```csharp
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Codecs.Psd;
using Morion.Graphics.Hardware;

HardwareAccelerationBootstrap.Register(); // D3D11 / Vulkan / Metal 硬體加速
Av1CodecBootstrap.Register();             // AV1 / AVIF / AVIS (8/10/12-bit)
HevcCodecBootstrap.Register();            // HEVC / HEIC / HEIF (8/10-bit)
JxlCodecBootstrap.Register();             // JPEG XL (8/16-bit int & FP16/FP32)
DngCodecBootstrap.Register();             // Adobe DNG RAW (12/14/16-bit)
PsdCodecBootstrap.Register();             // Adobe Photoshop PSD / PSB (1/8/16/32-bit & 多圖層)
```

## 3. WPF 實戰教學（`MorionWpfView`）

`MorionWpfView` 繼承自 `FrameworkElement`，內建 `WriteableBitmap` (`Pbgra32`) 髒矩形局部更新、`CompositionTarget.Rendering` VSync 節流動畫迴圈與 4 組 XAML `DependencyProperty`。

```xml
<Window x:Class="MyApp.MainWindow"
        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:mg="clr-namespace:Morion.Graphics.Views.WindowsDesktop;assembly=Morion.Graphics.Views.WindowsDesktop"
        Title="Morion WPF View" Width="960" Height="600">
    <Grid>
        <mg:MorionWpfView x:Name="CanvasView"
                          UseHardware="{Binding IsGpuEnabled}"
                          IsAnimating="{Binding IsPlaying}"
                          TargetFps="60"
                          AutoReleaseSurfaceOnUnload="True" />
    </Grid>
</Window>
```

```csharp
private PointF _cursorDip = new(240f, 160f);
private float _zoom = 1f;
private float _phase;

CanvasView.TickSurface += (canvas, tick) =>
{
    _phase += (float)(tick.Delta.TotalSeconds * 2.5);
};

CanvasView.PaintSurface += canvas =>
{
    canvas.Clear(Color.Rgb(18, 22, 30));
    canvas.FillCircle(_cursorDip, (28f + 6f * MathF.Sin(_phase)) * _zoom, Color.Rgba(72, 199, 242, 220));
};

CanvasView.PointerMovedLogical += e =>
{
    _cursorDip = e.LogicalPosition; // 自動換算後之邏輯 DIP 座標
    if ((e.Buttons & MorionPointerButtons.Left) != 0)
    {
        CanvasView.InvalidateLogical(new RectF(e.LogicalPosition.X - 40f, e.LogicalPosition.Y - 40f, 80f, 80f));
    }
};

CanvasView.PointerWheelLogical += e =>
{
    _zoom = Math.Clamp(_zoom + (e.WheelDelta > 0 ? 0.1f : -0.1f), 0.25f, 4.0f);
    CanvasView.InvalidateSurface();
};
```

## 4. WinForms 實戰教學（`MorionWinFormsView`）

`MorionWinFormsView` 繼承自 `System.Windows.Forms.Control`，預設關閉背景擦除以消除閃爍，並透過 `LockBits` + SIMD `ConvertRgbaToBgraSubRect` 執行零中繼配置的髒矩形局部重繪。

```csharp
var view = new MorionWinFormsView
{
    Dock = DockStyle.Fill,
    UseHardware = true,
    TargetFps = 60.0,
    IsAnimating = true
};

view.TickSurface += (canvas, tick) => _angle += (float)tick.Delta.TotalSeconds;
view.PaintSurface += canvas =>
{
    canvas.Clear(Color.Rgb(20, 24, 32));
    canvas.FillRect(new RectF(24f, 24f, 240f, 120f), Color.Rgb(88, 166, 255));
};

view.PointerPressedLogical += e =>
{
    view.InvalidateLogical(new RectF(e.LogicalPosition.X - 32f, e.LogicalPosition.Y - 32f, 64f, 64f));
};

if (view.TryCaptureSnapshot(out RgbaImage? snapshot) && snapshot is not null)
{
    File.WriteAllBytes("snapshot.png", ImageCodec.EncodePng(snapshot.Pixels, snapshot.Width, snapshot.Height));
}
```

## 5. WinUI 3 實戰教學（`MorionWinUiView` + `SwapChainPanel`）

`MorionWinUiView` 位於純 `net10.0`、零外部 NuGet 依賴且相容 **NativeAOT** 的 `Morion.Graphics.Views.Native` 組件。WinUI 3 / CsWinRT 2.x 或 NativeAOT 環境建議直接傳入 `((WinRT.IWinRTObject)MorionPanel).NativeObject.ThisPtr` 給 `MorionWinUiView.FromHandle`（亦保留 `Attach` 便利方法供支援 COM / `ComWrappers` 之物件使用）。

```csharp
_morionView = MorionWinUiView.FromHandle(
    ((WinRT.IWinRTObject)MorionPanel).NativeObject.ThisPtr,
    MorionPanel.ActualWidth,
    MorionPanel.ActualHeight,
    MorionPanel.CompositionScaleX,
    MorionPanel.CompositionScaleY,
    useHardware: true);

_morionView.PaintSurface += canvas =>
{
    canvas.Clear(Color.Rgb(16, 20, 28));
    canvas.FillCircle(new PointF(180f, 140f), 72f, Color.Rgb(72, 199, 242));
};
_morionView.NotifyLoaded(renderNow: true);
_morionView.StartAnimation(targetFps: 60.0);
```

## 6. 多視窗、多控件並行與局部像素放大鏡（`MorionPixelLoupe`）

每個控制項實例皆擁有獨立的 `MorionSurfaceController` 與繪圖表面（支援同視窗或跨視窗混用 `UseHardware = true` GPU 與 `UseHardware = false` CPU 後端，關閉任一子視窗絕不影響主視窗表面）。透過 `TryPresentLoupeFrom` 或 `MorionPixelLoupe` 可在**零每幀堆積配置**（`ArrayPool<byte>.Shared`）下實現三種局部放大模式：

```csharp
var loupeOptions = new MorionPixelLoupeOptions(
    ZoomFactor: 16,      // 支援 2x ~ 64x 最近鄰無模糊放大
    ShowPixelGrid: true, // 倍率 >= 4x 自動疊加 1px 像素格線
    ShowCrosshair: true  // 標示中心目標像素框線
);

// 模式 A：同視窗雙控件或跨視窗同步放大（支援 WPF <-> WinForms <-> WinUI 3 任意跨框架組合）
MainView.PointerMovedLogical += e =>
{
    // 1. 更新同視窗側欄放大鏡控件
    if (DockedLoupeView.TryPresentLoupeFrom(MainView.Controller, e.LogicalPosition, in loupeOptions, out MorionLoupeSample sample))
    {
        StatusText.Text = $"Pixel ({sample.SourcePixel.X}, {sample.SourcePixel.Y}) | {sample.CenterColor.ToHexRgba()}";
    }

    // 2. 同步更新任意數量的獨立浮動放大鏡視窗（每個視窗可設定不同倍率，如 12x / 24x / 32x）
    FloatingWin24x.LoupeView.TryPresentLoupeFrom(MainView.Controller, e.LogicalPosition, new MorionPixelLoupeOptions(ZoomFactor: 24), out _);
};

// 模式 B：單一畫布內嵌浮動放大鏡疊層（In-Canvas Lens Overlay）
MainView.PaintSurface += canvas =>
{
    RenderMainScene(canvas);
    MorionPixelLoupe.DrawCanvasOverlay(
        canvas, MainView.Controller, _cursorDip,
        MainView.LogicalWidth, MainView.LogicalHeight,
        in loupeOptions, out _, lensSizeDip: 144f);
};

// 模式 C：直接從 16-bit DNG / Rgba16161616 / FP16 HDR 原始緩衝局部放大並讀取完整 16-bit 數值
if (MorionPixelLoupe.TryPresentFromPixmap(
    raw16Bytes, in raw16Info, new PointI(px, py),
    DockedLoupeView.Controller, in loupeOptions, out MorionLoupeSample rawSample))
{
    Console.WriteLine($"16-bit RGB = ({rawSample.R16}, {rawSample.G16}, {rawSample.B16})");
}
```

## 7. 零配置高色深影像直呈保留與串流影片直出

當控制項即使已訂閱 `PaintSurface`，呼叫 `TryDisplayImage` 或 `PresentPixmap` 時，`Controller.IsDirectPixmapActive` 會自動保留直呈影像並切換為清晰最近鄰縮放，不會被視窗重繪事件覆蓋；欲切回 `PaintSurface` 畫布渲染時，僅需呼叫 `InvalidateSurface()` 或 `ResumeCanvasRendering()`。

```csharp
// A. 一行直出 10-bit AVIF / HEIC、16-bit DNG RAW 或 FP16 JPEG XL（支援重繪保留與放大鏡直接取樣）
if (!view.TryDisplayImage(encodedBytes, out PixmapInfo info, out string? err))
    throw new InvalidOperationException(err);

// B. 零配置解碼 MP4 (10-bit AV1 / HEVC) 至 256-byte 對齊 Stride 緩衝區並直接上屏
int alignedStride = ((width * 4) + 255) & ~255;
byte[] reusableBuffer = GC.AllocateUninitializedArray<byte>(alignedStride * height);

if (!VideoReader.TryOpenFile("clip_10bit_av1.mp4", out VideoReader? videoReader, out string? videoErr) || videoReader is null)
    throw new InvalidOperationException(videoErr);
using (videoReader)
{
    while (videoReader.TryReadNextFramePixmapInto(
        reusableBuffer,
        out VideoSpanFrameInfo frame,
        targetFormat: PixelFormat.Bgra8888,
        destinationRowBytes: alignedStride))
    {
        PixmapInfo info = frame.Info;
        view.PresentPixmap(reusableBuffer, in info, rowBytes: alignedStride);
    }
}
```

## 8. Adobe Photoshop PSD / PSB 多圖層與高色深實戰（`Morion.Graphics.Codecs.Psd`）

引用 `Morion.Graphics.Codecs.Psd` 後，`Morion.Graphics.SourceGen` 會於編譯期自動註冊外掛（亦可顯式呼叫 `PsdCodecBootstrap.Register()`）。除可透過 `view.TryDisplayImage(psdBytes, ...)` 直接在三套桌面控制項與局部放大鏡檢視 1/8/16/32-bit `.psd` 與大型 `.psb` 外，亦支援零像素解碼檢視圖層清單、單獨抽離任一高色深圖層與多圖層無損編碼：

```csharp
using Morion.Graphics.Codecs.Psd;
using Morion.Graphics.Imaging;

// A. 零像素解碼讀取 PSD / PSB 文件資訊與 UTF-16BE Unicode (luni) 圖層清單
if (PsdCodec.TryReadDocumentInfo(psdBytes, out PsdDocumentInfo? doc, out string? err))
{
    foreach (PsdLayerInfo layer in doc.Layers)
    {
        Console.WriteLine($"[{layer.Index}] {layer.Name} | {layer.Bounds} | Visible={layer.IsVisible} | Blend={layer.BlendMode}");
    }
}

// B. 單獨抽離指定圖層（保留 8-bit / 16-bit Rgba16161616 / 32-bit RgbaF32 原生精度與圖層遮罩）
if (PsdCodec.TryDecodeLayerPixmap(psdBytes, layerIndex: 1, out Pixmap? layerPixmap, out PsdLayerInfo meta, out err))
{
    view.DisplayPixmap(layerPixmap);
}

// C. 編碼輸出含繁體中文圖層名稱與相容預覽圖之多圖層 PSD / PSB（16/32-bit 自動寫入 Lr16 / Lr32 規範區塊）
byte[] outputPsd = PsdCodec.EncodeLayered(
    canvasWidth: 1024,
    canvasHeight: 768,
    layers:
    [
        new PsdLayerInput("背景基準層", basePixmap16Bit),
        new PsdLayerInput("缺陷標記層", overlayPixmap16Bit, Left: 64, Top: 48, BlendMode: PsdBlendMode.Screen)
    ],
    options: new PsdEncodeOptions(PsdCompression.ZipPrediction, IsPsb: false, Dpi: 144f));
```

> **效能提示（`v1.1.0` 緊密連續 SIMD 直通快路）**：當傳入 `PixelConverter.Convert`、`ImageCodec.TryDecodePixmapInto` 或 `VideoReader.TryReadNextFramePixmapInto` 的 `rowBytes` 為 `0` 或等於 `width * BytesPerPixel`（緊密連續佈局）時，全 13 種 `PixelFormat` 皆會跳過逐列 `Slice` 跨距迴圈，直接進入 `w * h` 單通 AVX-512 / AVX2 / SSSE3 / NEON 連續記憶體核心並搭配 `[ThreadStatic]` 單槽快取達成 `0` GC。
