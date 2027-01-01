# RFC-001：`Morion.Graphics.Gpu` — 全平台零相依現代與傳統雙軌 GPU RHI 與 `MorionSL` 架構規格書

> [!IMPORTANT]
> 本規格書定義 Morion Graphics 的底層 3D／通用 GPU RHI 定案架構，目標基準為 **.NET 10+（C# 14 / 100% NativeAOT & ILLink Trimmable）**、**100% 零外部原生動態庫隨附**、**0 第三方 NuGet 相依**，並明確 **排除 OpenGL ES 3.0**。本文件為已核准之架構基準，已歸檔至 `docs/architecture/RFC-001-Morion-Gpu-Rhi.md`。

---

## 1. 文件資訊、核心定位與設計原則

| 欄位 | 內容 |
| :--- | :--- |
| **文件編號** | `RFC-001` |
| **狀態** | Accepted — 已定案（已歸檔至 `docs/architecture/RFC-001-Morion-Gpu-Rhi.md`） |
| **目標基準** | `.NET 10+` / `C# 14` / `NativeAOT` / `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` |
| **目標版本線** | `Morion.Graphics` `v1.2+`（獨立新套件群，零膨脹既有 `2.20 MB` 2D 核心） |
| **涵蓋後端（6）** | `Direct3D 12`、`Vulkan 1.1+`、`Metal 2/3`、`Direct3D 11`、`Desktop OpenGL 4.5 Core`、`Software SIMD` |
| **明確排除** | `OpenGL ES 3.0`、已棄用之 macOS `OpenGL 4.1`、任何須隨附發行之外部原生 DLL/SO/Dylib |

### 1.1 核心設計信條（對齊 Morion v2.1 架構規範）

1. **Public `sealed` OOP 門面 × Internal `unmanaged` DOP SoA 核心**：對外暴露領域語意清晰的 `sealed` 類別與 8-byte 零值無效版本化 Handle；內部狀態一律置於扁平 `where T : unmanaged` 連續陣列，消除 GC 參考與寫屏障，嚴禁洩漏內部陣列、原始索引或原生指標。
2. **現代顯式核心（Modern Explicit Core）統管雙軌管線**：底層 RHI 以不可變 PSO、`GpuBindGroup`、`GpuRenderPass`、`readonly ref struct` CommandEncoder 為單一真相來源；上層同時提供宣告式 DAG 可自訂管線 **`GpuRenderGraph`** 與傳統狀態式相容門面 **`LegacyPipelineContext`**，徹底避免為六個後端撰寫兩套重複實作。
3. **穩態熱路徑嚴格 `0 B` GC 配置**：單幀內所有命令錄製、`RenderGraph` 編譯、Barrier 寫入、PSO 快取查詢、Draw/Dispatch 與 SwapChain 呈現皆達成 `Allocated = 0 B`（`GC 0/0/0`），並禁用閉包捕獲與例外控制流。
4. **明確排除 GLES 3.0，拉高全平台能力基線**：全六大後端（含 `Software SIMD`）100% 統一保證 **Compute Shader、SSBO/UAV（`std430`）、`DrawIndirect`/`DrawIndexedIndirect`/`DispatchIndirect`、MRT（≥ 8 目標）、顯式靜態槽位綁定（Explicit Binding Slots）**。
5. **100% 零外部原生動態庫 + 100% 純託管 SIMD 軟體回退**：僅呼叫作業系統／驅動程式內建系統庫（零捆綁 `shaderc`、`glslang`、`dxcompiler.dll`、`MoltenVK`）；無 GPU 環境自動平滑回退 `SoftwareGpuBackend`，同時充當所有硬體後端的 CI Golden Reference。

### 1.2 遊戲引擎生態定位與嚴格分層

- **納入完整模組化遊戲引擎藍圖（`Morion.Engine.*`）**：在 `Morion.Graphics.Gpu`（底層 RHI）之上，規劃獨立可選的純 .NET 10 NativeAOT 引擎生態套件群，涵蓋：
  - **`Morion.Engine.Ecs`**：DOP SoA 實體元件系統（直接採用 Morion v2.1 零值無效 `EntityId(int Index, uint Version)`、Chunk SoA 佈局、Commit Barrier 與 SourceGen `TickAll()`）。
  - **`Morion.Engine.Physics`**：純託管 SIMD 剛體動力學、寬／窄階段碰撞偵測與空間查詢。
  - **`Morion.Engine.Audio`**：零外部原生動態庫之系統原生音訊混音管線（WASAPI / CoreAudio / ALSA / AAudio）。
  - **`Morion.Engine.MaterialGraph`**：可視化材質節點圖與節點編輯器 UI，直接編譯輸出至共用 **`Structured SSA IR`**（無需手寫著色器文字即可跨六大後端）。
  - **`Morion.Engine.Editor`**：跨平台場景編輯器，以 Morion 既有 2D `FrameCanvas` / 圖表 / 視窗控制項與 3D RHI 同幀零複製整合。
- **單向相依原則**：`Morion.Engine.*` 單向依賴 `Morion.Graphics.Gpu` 與 `Morion.Graphics`；底層 RHI 不反向耦合任何引擎模組，確保僅需 2D 或純 RHI 的專案依然輕量且可精準裁剪。

### 1.3 明確非目標（Non-Goals）

- **不隨附任何外部原生編譯器或轉譯層**：不打包 `libshaderc`、`glslang`、`dxcompiler.dll`、`dxil.dll` 或 `MoltenVK`。
- **不膨脹既有 2D 核心**：[Morion.Graphics.csproj](../../src/Morion.Graphics/Morion.Graphics.csproj) 維持 `2.20 MB` 與現有 [IGraphicsBackend.cs](../../src/Morion.Graphics/Surface/IGraphicsBackend.cs) 契約不變。
- **不支援 GLES 3.0 與 macOS OpenGL 4.1**：Android 現代管線聚焦 `Vulkan 1.1+`（無 Vulkan 則退回 `Software SIMD`）；Apple 平台僅支援原生 `Metal 2/3`。
- **不在傳統／軟體後端做半殘現代擴充模擬**：`D3D11`、`OpenGL 4.5 Core` 與 `Software SIMD` 不強行模擬 `ModernExplicit` 特性，保持設計乾淨。

### 1.4 執行域分級（Execution Domains）

| 執行域 | RHI 對應範圍 | 託管配置規範 | 反射與動態碼規範 |
| :--- | :--- | :--- | :--- |
| **Hot Path** | 每幀命令錄製（`GpuCommandEncoder` / `RenderPass` / `ComputePass`）、`GpuRenderGraph.Compile` / `Execute`、Barrier 計算、`LegacyPipelineContext` PSO 快取查詢、`Draw*` / `Dispatch*` | **嚴格 `0 B`**（禁 `new class`、陣列、裝箱、閉包、LINQ、虛擬派發、例外控制流） | **嚴格禁止** |
| **Warm Steady-State** | `SwapChain.Acquire` / `Present`、Frame-in-Flight Ring 換幀、Deferred Deletion 佇列回收、Staging 上傳、Sub-allocator 區塊申請與歸還 | 初始化後**淨新增 `0 B`**（重用預配池與 Ring Buffer） | **嚴格禁止** |
| **Cold Path** | `GpuInstance` 建立、硬體探測、Shader 編譯（`MorionSL`）、PSO 建立、BindGroupLayout 建立、SwapChain 重建、錯誤訊息組裝 | 允許常規配置以換取可讀性（長期容器必指定初始容量） | **禁止執行期反射與動態生成**（保 100% NativeAOT） |
| **Test & Tooling** | Conformance 視覺保真度測試、`0L` 配置斷言、`spirv-val` 驗證、`d3dcompiler_47` 驗證、`MorionShaderGenerator` 雙次快取測試、`PublishAot=true` 冒煙測試 | `// Arrange` 允許配置；**熱路徑 `// Act` 暖機後必斷言 `0L`** | CoreCLR 測試允許 `MSTest` + `NSubstitute` |

---

## 2. 系統分層架構、套件拓樸與 ILLink 裁剪設計

### 2.1 系統分層總覽

```mermaid
flowchart TD
    Engine["上層模組化引擎生態 — Morion.Engine.* (ECS / Physics / Audio / MaterialGraph / SceneEditor)"]
    App["使用者自訂管線 (Forward PBR / Deferred / GPU-Driven / 3D 圖表 / 2D+3D 混合)"]

    subgraph DualTrack["雙軌抽象管線層"]
        RG["GpuRenderGraph (現代宣告式 DAG / 自動 Barrier / Transient Aliasing)"]
        LC["LegacyPipelineContext (傳統狀態式門面 / 0 B PSO 快取 / UBO Ring)"]
    end

    subgraph ShaderLayer["統一著色與編譯期生成層"]
        MGSL["MorionSL Compiler (AST -> Structured SSA IR -> 5 Emitters)"]
        SG["Morion.Graphics.SourceGen (預編譯 RVA Bytecode & 強型別 Struct)"]
        PT["Native Bytecode Passthrough (SPIR-V / 離線簽章 DXIL / HLSL / MSL / GLSL)"]
    end

    subgraph CoreRHI["核心 RHI 層 — Morion.Graphics.Gpu"]
        API["sealed OOP 門面 + Zero-is-Invalid Versioned Handles + readonly ref struct Encoder"]
        MEM["TLSF Sub-allocator 契約 + Frame Ring (N=3) + GpuMemoryAccounting"]
    end

    subgraph Backends["六大統一後端層 (皆滿足 CoreBaseline 能力)"]
        D3D12["Direct3D 12 (Win 現代主力 / SM 5.1 DXBC)"]
        VK["Vulkan 1.1+ (Win / Linux / Android 現代主力)"]
        MTL["Metal 2/3 (macOS / iOS 現代主力 / 純 objc_msgSend)"]
        D3D11["Direct3D 11 (Win 傳統主力 / 2D D2D1 零複製共享)"]
        GL45["Desktop OpenGL 4.5 Core (Win / Linux 傳統主力)"]
        SW["Software SIMD (全平台自動回退 / CI 黃金基準)"]
    end

    subgraph Present["呈現與 2D 互通層"]
        SC["Direct GPU SwapChain (零回讀直出)"]
        G2D["Morion 2D FrameCanvas (雙向互通 / Overlay Pass)"]
    end

    Engine --> App
    Engine --> MGSL
    App --> RG
    App --> LC
    RG --> API
    LC --> API
    MGSL --> API
    SG --> MGSL
    PT --> API
    API --> MEM
    API --> D3D12
    API --> VK
    API --> MTL
    API --> D3D11
    API --> GL45
    API --> SW
    D3D12 --> SC
    VK --> SC
    MTL --> SC
    D3D11 --> SC
    GL45 --> SC
    D3D11 <--> G2D
    D3D12 <--> G2D
    VK <--> G2D
    MTL <--> G2D
```

### 2.2 套件拆分與模組邊界

所有新套件沿用 `MorionGraphics` 的零外部 NuGet 相依政策、單一 `.cs` 嚴格 `<= 1000` 行（目標 `300~600` 行）與語意化命名（嚴禁 `Phase` + 數字）。

| 套件名稱 | `unsafe` | 目標平台 | 核心職責與依賴關係 |
| :--- | :---: | :--- | :--- |
| **`Morion.Graphics.Gpu`** | `true`（僅隔離於 `internal` `AlignedNativeBuffer` 之 64B 對齊 `NativeMemory.AlignedAlloc`，公開門面與熱路徑皆零指標） | 全平台（`net10.0`） | 公開 `sealed` OOP 門面、版本化 Handle、`readonly ref struct` Encoder、`GpuRenderGraph`、`LegacyPipelineContext`、`MorionSL` 前端 / SSA IR / 五目標 Emitter（含純 C# SPIR-V Binary Emitter）、`IGpuBackend` 內部契約與純託管 SIMD `SoftwareGpuBackend`（SIMD 熱路徑隔離於 `*.Simd.cs` 並使用可攜式 `Vector128/256/512<T>` 與硬體內建函式）。 |
| **`Morion.Graphics.Gpu.Direct3D`** | `true` | Windows | `Direct3D 12`（現代主力）與 `Direct3D 11`（傳統主力，可與 [D2D1HardwareGraphicsBackend.cs](../../src/Morion.Graphics.Hardware/D2D1HardwareGraphicsBackend.cs) 共享 `ID3D11Device`）；復用並升級 [D3D12VideoInterop.cs](../../src/Morion.Graphics.Hardware/Interop/D3D12VideoInterop.cs) 與 [D3D11BatchInterop.cs](../../src/Morion.Graphics.Hardware/Interop/D3D11BatchInterop.cs)。 |
| **`Morion.Graphics.Gpu.Vulkan`** | `true` | Windows / Linux / Android | 統一 `Vulkan 1.1+` 後端；整合擴充 [LinuxVulkanInterop.cs](../../src/Morion.Graphics.Hardware/CrossPlatform/LinuxVulkanInterop.cs)、[LinuxVulkanInterop.Pipeline.cs](../../src/Morion.Graphics.Hardware/CrossPlatform/LinuxVulkanInterop.Pipeline.cs) 與 [LinuxVulkanDevice.cs](../../src/Morion.Graphics.Hardware/CrossPlatform/LinuxVulkanDevice.cs) 至全平台 `vulkan-1.dll` / `libvulkan.so.1` / `libvulkan.so`。 |
| **`Morion.Graphics.Gpu.Metal`** | `true` | macOS / iOS | `Metal 2/3` 純 `objc_msgSend` 零 C-Shim 後端；擴充 [MacOsMetalNativeBridge.cs](../../src/Morion.Graphics.Hardware/CrossPlatform/MacOsMetalNativeBridge.cs) 與 [MacOsMetalPipeline.cs](../../src/Morion.Graphics.Hardware/CrossPlatform/MacOsMetalPipeline.cs)（新增 `MTLDepthStencilState`、`MTLVertexDescriptor`、`MTLComputePipelineState`、`MTLHeap`、`MTLArgumentEncoder`、`CAMetalLayer`）。 |
| **`Morion.Graphics.Gpu.OpenGl`** | `true` | Windows / Linux | 純粹 **Desktop OpenGL 4.5 Core** 後端（WGL + EGL/GLX，**完全不含 GLES 3.0 雙軌程式碼**）；使用 DSA、`glClipControl`、`ARB_buffer_storage` 與 `layout(binding=N)`。 |
| **`Morion.Graphics.SourceGen`**（擴充） | `false` | 編譯期分析器 | 沿用 [MorionPluginAutoInitGenerator.cs](../../src/Morion.Graphics.SourceGen/MorionPluginAutoInitGenerator.cs) 以 `[assembly: MorionPluginInitializer(..., order)]` 確定性自動註冊後端（`Order`: D3D12=10 / Metal=10 / Vulkan=20 / D3D11=30 / OpenGL=40 / Software=100）；另新增 `MorionShaderGenerator` 處理 `[MorionShader]` 與 `.mgsl` `AdditionalTexts`。 |
| **`Morion.Graphics.Views.Native` / `Views.WindowsDesktop`**（擴充） | 依現有 | Windows / Linux / Android | 新增零回讀 `IGpuSurfaceTarget`、`MorionWinUiGpuView`（擴充 [WinUiSwapChainBridge.cs](../../src/Morion.Graphics.Views.Native/WinUiSwapChainBridge.cs)）與 `MorionWpfGpuView`（`D3DImage` / `HwndHost` 雙模式）。 |
| **`Morion.Engine.*`**（後續擴充層，M6+） | `false`（Audio/SIMD 隔離） | 全平台（`net10.0`） | 獨立可選之 DOP SoA `Ecs`、SIMD `Physics`、系統原生 `Audio`、直出 SSA IR 之 `MaterialGraph` 與 `SceneEditor` UI；單向依賴 `Morion.Graphics.Gpu` 與 `Morion.Graphics`。 |

### 2.3 ILLink / NativeAOT 功能開關與 RID 自動裁剪

延續 [HardwareFeatureSwitches.cs](../../src/Morion.Graphics.Hardware/HardwareFeatureSwitches.cs) 與 [Morion.Graphics.Hardware.targets](../../src/Morion.Graphics.Hardware/buildTransitive/Morion.Graphics.Hardware.targets) 的 `[FeatureSwitchDefinition]` + `RuntimeHostConfigurationOption Trim="true"` 設計，各後端套件提供下列 MSBuild 屬性：

| MSBuild 屬性 | Runtime Switch 名稱 | `PublishTrimmed` / `PublishAot` 預設 RID 自動裁剪規則 |
| :--- | :--- | :--- |
| `<MorionEnableGpuD3D12>` | `Morion.Graphics.Gpu.EnableD3D12` | 非 `win-*` 時自動設為 `false` |
| `<MorionEnableGpuD3D11>` | `Morion.Graphics.Gpu.EnableD3D11` | 非 `win-*` 時自動設為 `false` |
| `<MorionEnableGpuVulkan>` | `Morion.Graphics.Gpu.EnableVulkan` | `osx-*` / `ios-*` 時自動設為 `false`（不捆綁 MoltenVK） |
| `<MorionEnableGpuMetal>` | `Morion.Graphics.Gpu.EnableMetal` | 非 `osx-*` / `ios-*` 時自動設為 `false` |
| `<MorionEnableGpuOpenGl>` | `Morion.Graphics.Gpu.EnableOpenGl` | `android-*`、`linux-bionic-*`、`osx-*`、`ios-*` 時自動設為 `false` |
| `<MorionEnableGpuSoftware>` | `Morion.Graphics.Gpu.EnableSoftware` | 預設 `true`（僅於純 GPU 專機極致瘦身時可顯式設為 `false`） |

---

## 3. 統一數值規約、座標系對齊與能力分級

### 3.1 統一幾何與座標規約（Canonical Conventions）

- **世界與視圖空間**：右手座標系（`+X` 右、`+Y` 上、`+Z` 朝向觀察者，與 glTF 2.0 / WebGPU 一致）。
- **NDC Clip Space**：`X ∈ [-1, 1]`（向右為正）、`Y ∈ [-1, 1]`（向上為正）、**深度 `Z ∈ [0, 1]`**（同時支援 Standard Depth `[0→1]` 與 Reversed-Z `[1→0]`）。
- **紋理座標 UV**：`(0, 0)` 為**左上角（Top-Left）**，完全對齊 Morion 2D `Pixmap` Top-Down 記憶體佈局。
- **預設正面捲繞**：`CCW`（逆時針；可於 `GpuRasterizerState.FrontFace` 切換為 `CW`）。

### 3.2 六大後端座標、深度與紋理原點對齊表

| 後端 | NDC Y 軸處理 | 深度範圍 `[0, 1]` 處理 | 紋理左上原點 `(0, 0)` | Shader 是否需條件翻轉？ |
| :--- | :--- | :--- | :--- | :---: |
| **Direct3D 12** | 原生 `Y↑` | 原生 `[0, 1]` | 原生左上 | **否** |
| **Direct3D 11** | 原生 `Y↑` | 原生 `[0, 1]` | 原生左上 | **否** |
| **Vulkan 1.1+** | 統一使用 Vulkan 1.1 核心負高度 Viewport（`y = h`, `height = -h`）反轉 Y 軸 | 原生 `[0, 1]` | 原生左上 | **否** |
| **Metal 2 / 3** | 原生 `Y↑` | 原生 `[0, 1]` | 原生左上 | **否** |
| **Desktop OpenGL 4.5 Core** | 初始化強制 `glClipControl(GL_UPPER_LEFT, GL_ZERO_TO_ONE)`；FBO 渲染與上傳規約統一，僅於最終呈現至預設 Backbuffer 時執行一致的 Y 方向處理 | `GL_ZERO_TO_ONE` 原生 `[0, 1]` | 統一 Top-Down 紋理上傳／取樣座標（無舊式 Z 精度損失） | **否** |
| **Software SIMD** | 原生 `Y↑` | 原生 `[0, 1]` | 原生左上 | **否** |

### 3.3 三級能力分級矩陣（`GpuFeatureTier`）

因明確排除 GLES 3.0，`CoreBaseline` 門檻大幅提高且全平台完全對齊：

| 能力等級 | 包含功能 | D3D12 | Vulkan 1.1+ | Metal 2/3 | D3D11 | OpenGL 4.5 Core | Software SIMD |
| :--- | :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| **`CoreBaseline`**（全後端 100% 保證） | VS / PS / CS、VBO / IBO、Depth / Stencil、MRT（≥ 8）、Instancing、SSBO/UAV（`std430`）、`DrawIndirect` / `DrawIndexedIndirect` / `DispatchIndirect`、Static Explicit Bindings（Set 0–3）、Texture 2D / 2DArray / 3D / Cube / Mipmap / MSAA、PushConstants 語意（≤ 128 B） | ◯ | ◯ | ◯ | ◯ | ◯ | ◯ |
| **`ModernExplicit`**（現代進階） | Unbounded Bindless Descriptor Arrays、Multi-threaded Command Recording、Async Compute Queue、Dedicated Transfer Queue、TBDR Transient / Memoryless Attachments、Pipeline Cache 序列化、GPU Timestamp Query | ◯（SM 5.1 `spaceN`） | ◯（1.2 / Ext） | ◯（ArgBuf Tier 2） | ✕（直接不做） | ✕（直接不做） | ✕（直接不做） |
| **`NextGenPassthrough`**（離線原生 Bytecode 選配） | Mesh / Amplification Shaders、Hardware Ray Tracing、SM 6.x Wave Ops | ◯（離線簽章 DXIL） | ◯（擴充 SPIR-V） | ◯（Metal 3） | ✕ | ✕ | ✕ |

> [!NOTE]
> `ModernExplicit` 僅由真正具備現代顯式架構的三大後端（`D3D12`、`Vulkan 1.1+`、`Metal 2/3`）原生實作；`D3D11`、`OpenGL 4.5 Core` 與 `Software SIMD` 專注完整落實 `CoreBaseline`，對 `ModernExplicit` 特性直接回報 `false` / `GpuErrorCode.UnsupportedFeature`，不浪費工程成本做脆弱的半殘模擬或廠商私有擴充 Hack。

---

## 4. 核心 RHI 公開 OOP 門面與 DOP 內部資料模型

### 4.1 零值無效版本化 Handle（Zero-is-Invalid Versioned Handles）

所有 GPU 資源句柄皆為 `8 bytes` 不可變 `unmanaged` 值型別。有效 `Version` 自 **`1`** 起算（遞增溢位回捲時強制跳過 `0`），使 `default`（`Index = 0, Version = 0`）恆代表無效 `None`：

```csharp
namespace Morion.Graphics.Gpu;

public readonly record struct GpuBufferHandle(int Index, uint Version) { public bool IsValid => Version != 0; }
public readonly record struct GpuTextureHandle(int Index, uint Version) { public bool IsValid => Version != 0; }
public readonly record struct GpuTextureViewHandle(int Index, uint Version) { public bool IsValid => Version != 0; }
public readonly record struct GpuSamplerHandle(int Index, uint Version) { public bool IsValid => Version != 0; }
public readonly record struct GpuShaderModuleHandle(int Index, uint Version) { public bool IsValid => Version != 0; }
public readonly record struct GpuBindGroupLayoutHandle(int Index, uint Version) { public bool IsValid => Version != 0; }
public readonly record struct GpuBindGroupHandle(int Index, uint Version) { public bool IsValid => Version != 0; }
public readonly record struct GpuPipelineLayoutHandle(int Index, uint Version) { public bool IsValid => Version != 0; }
public readonly record struct GpuGraphicsPipelineHandle(int Index, uint Version) { public bool IsValid => Version != 0; }
public readonly record struct GpuComputePipelineHandle(int Index, uint Version) { public bool IsValid => Version != 0; }
public readonly record struct GpuFenceHandle(int Index, uint Version) { public bool IsValid => Version != 0; }
public readonly record struct GpuQueryPoolHandle(int Index, uint Version) { public bool IsValid => Version != 0; }
```

**內部 DOP 儲存結構**：後端內部一律以 `SlotPool<TState> where TState : unmanaged` 管理所有資源槽位，採用連續陣列（`TState[] _states`、`uint[] _versions`、`int[] _freeList`）搭配 Commit Barrier 與 Generation 校驗：

- 任何已銷毀或 `default` 的 Handle 在解析時立刻回傳失敗（`GpuErrorCode.InvalidHandle`），杜絕 Use-After-Free 與原生指標懸空。
- 平行錄製期間嚴禁縮擴容或搬移 SoA 槽位；資源增刪與延遲銷毀統一於安全的 Commit Barrier / Frame 切換點提交。

### 4.2 核心公開門面 API（C# 14 簽章規格）

```csharp
namespace Morion.Graphics.Gpu;

public sealed class GpuInstance : IDisposable
{
    public static GpuInstance Create(in GpuInstanceOptions options);
    public int EnumerateAdaptersInto(Span<GpuAdapterInfo> destination);
    public bool TryCreateDevice(
        in GpuDeviceRequest request,
        out GpuDevice? device,
        out GpuError error);
}

public sealed class GpuDevice : IDisposable
{
    public GpuBackendKind BackendKind { get; }
    public GpuDeviceFeatures Features { get; }
    public GpuQueue GraphicsQueue { get; }
    public GpuQueue ComputeQueue { get; }
    public GpuQueue TransferQueue { get; }

    public GpuResult<GpuBufferHandle> CreateBuffer(in GpuBufferDesc desc);
    public GpuResult<GpuTextureHandle> CreateTexture(in GpuTextureDesc desc);
    public GpuResult<GpuTextureViewHandle> CreateTextureView(GpuTextureHandle tex, in GpuTextureViewDesc desc);
    public GpuResult<GpuSamplerHandle> CreateSampler(in GpuSamplerDesc desc);
    public GpuResult<GpuShaderModuleHandle> CreateShaderModule(in GpuShaderModuleDesc desc);
    public GpuResult<GpuBindGroupLayoutHandle> CreateBindGroupLayout(in GpuBindGroupLayoutDesc desc);
    public GpuResult<GpuBindGroupHandle> CreateBindGroup(in GpuBindGroupDesc desc);
    public GpuResult<GpuPipelineLayoutHandle> CreatePipelineLayout(in GpuPipelineLayoutDesc desc);
    public GpuResult<GpuGraphicsPipelineHandle> CreateGraphicsPipeline(in GpuGraphicsPipelineDesc desc);
    public GpuResult<GpuComputePipelineHandle> CreateComputePipeline(in GpuComputePipelineDesc desc);
    public GpuResult<GpuFenceHandle> CreateFence(ulong initialValue = 0);
    public GpuResult<GpuQueryPoolHandle> CreateQueryPool(in GpuQueryPoolDesc desc);

    // 銷毀操作一律排入 Fence 驅動之 Deferred Deletion Queue，安全非同步釋放
    public void Destroy(GpuBufferHandle handle);
    public void Destroy(GpuTextureHandle handle);
    public void Destroy(GpuTextureViewHandle handle);
    public void Destroy(GpuSamplerHandle handle);
    public void Destroy(GpuShaderModuleHandle handle);
    public void Destroy(GpuBindGroupLayoutHandle handle);
    public void Destroy(GpuBindGroupHandle handle);
    public void Destroy(GpuPipelineLayoutHandle handle);
    public void Destroy(GpuGraphicsPipelineHandle handle);
    public void Destroy(GpuComputePipelineHandle handle);
    public void Destroy(GpuFenceHandle handle);
    public void Destroy(GpuQueryPoolHandle handle);

    public GpuCommandPool CreateCommandPool(GpuQueueKind queueKind = GpuQueueKind.Graphics);
    public GpuResult<GpuSwapChain> CreateSwapChain(in GpuSwapChainDesc desc);

    public GpuErrorCode WriteBuffer<T>(GpuBufferHandle buffer, ulong offsetBytes, ReadOnlySpan<T> data) where T : unmanaged;
    public bool TryMapBuffer<T>(GpuBufferHandle buffer, ulong offsetBytes, int elementCount, GpuMapMode mode, out GpuMappedLease<T> lease) where T : unmanaged;
    public GpuErrorCode TryReadTextureInto(GpuTextureHandle texture, Span<byte> destination, in PixmapInfo info, int rowBytes = 0);

    public void BeginFrame();
    public void EndFrame();
    public void WaitIdle();
}

public sealed class GpuQueue
{
    public GpuQueueKind Kind { get; }
    public GpuErrorCode Submit(ReadOnlySpan<GpuCommandBuffer> commandBuffers);
    public GpuErrorCode SubmitAndSignal(ReadOnlySpan<GpuCommandBuffer> commandBuffers, GpuFenceHandle fence, ulong signalValue);
}

// RAII 零配置映射租約（using var _ = lease;）
public readonly ref struct GpuMappedLease<T> where T : unmanaged
{
    public Span<T> Span { get; }
    public bool IsValid { get; }
    public void Dispose();
}
```

### 4.3 零配置 `readonly ref struct` 命令錄製原語

```csharp
public readonly ref struct GpuCommandEncoder
{
    public GpuRenderPassEncoder BeginRenderPass(in GpuRenderPassDesc desc);
    public GpuComputePassEncoder BeginComputePass();
    public void CopyBufferToBuffer(GpuBufferHandle src, ulong srcOffset, GpuBufferHandle dst, ulong dstOffset, ulong byteLength);
    public void CopyBufferToTexture(in GpuBufferTextureCopy src, GpuTextureHandle dst, in GpuExtent3D extent);
    public void CopyTextureToBuffer(GpuTextureHandle src, in GpuBufferTextureCopy dst, in GpuExtent3D extent);
    public void CopyTextureToTexture(GpuTextureHandle src, GpuTextureHandle dst, in GpuTextureCopyRegion region);
    public void BlitTexture(GpuTextureHandle src, GpuTextureHandle dst, in GpuBlitRegion region, GpuFilterMode filter);
    public void PipelineBarrier(ReadOnlySpan<GpuBufferBarrier> bufferBarriers, ReadOnlySpan<GpuTextureBarrier> textureBarriers);
    public void WriteTimestamp(GpuQueryPoolHandle pool, uint queryIndex);
    public GpuCommandBuffer Finish();
}

public readonly ref struct GpuRenderPassEncoder
{
    public void SetPipeline(GpuGraphicsPipelineHandle pipeline);
    public void SetBindGroup(uint groupIndex, GpuBindGroupHandle group, ReadOnlySpan<uint> dynamicOffsets = default);
    public void SetPushConstants<T>(GpuShaderStage stages, uint offsetBytes, in T data) where T : unmanaged;
    public void SetVertexBuffer(uint slot, GpuBufferHandle buffer, ulong offsetBytes = 0);
    public void SetIndexBuffer(GpuBufferHandle buffer, GpuIndexFormat format, ulong offsetBytes = 0);
    public void SetViewport(float x, float y, float width, float height, float minDepth = 0f, float maxDepth = 1f);
    public void SetScissor(int x, int y, uint width, uint height);
    public void SetBlendConstants(float r, float g, float b, float a);
    public void SetStencilReference(uint reference);
    public void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0);
    public void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int vertexOffset = 0, uint firstInstance = 0);
    public void DrawIndirect(GpuBufferHandle indirectBuffer, ulong offsetBytes, uint drawCount, uint strideBytes);
    public void DrawIndexedIndirect(GpuBufferHandle indirectBuffer, ulong offsetBytes, uint drawCount, uint strideBytes);
    public void Dispose(); // EndRenderPass()
}

public readonly ref struct GpuComputePassEncoder
{
    public void SetPipeline(GpuComputePipelineHandle pipeline);
    public void SetBindGroup(uint groupIndex, GpuBindGroupHandle group, ReadOnlySpan<uint> dynamicOffsets = default);
    public void SetPushConstants<T>(uint offsetBytes, in T data) where T : unmanaged;
    public void Dispatch(uint groupCountX, uint groupCountY, uint groupCountZ);
    public void DispatchIndirect(GpuBufferHandle indirectBuffer, ulong offsetBytes);
    public void Dispose(); // EndComputePass()
}
```

### 4.4 行動端 TBDR 友善的 `RenderPass` 與 `TransientMemoryless` 契約

```csharp
public enum GpuLoadOp : byte { Load = 0, Clear = 1, DontCare = 2 }
public enum GpuStoreOp : byte { Store = 0, DontCare = 1 }

[Flags]
public enum GpuTextureUsage : uint
{
    None = 0,
    TransferSrc = 1 << 0,
    TransferDst = 1 << 1,
    Sampled = 1 << 2,
    Storage = 1 << 3,
    ColorAttachment = 1 << 4,
    DepthStencilAttachment = 1 << 5,
    /// <summary>提示 Vulkan 使用 LAZILY_ALLOCATED、Metal 使用 StorageModeMemoryless、D3D12 使用 RenderPass Discard。</summary>
    TransientMemoryless = 1 << 6,
}

public readonly record struct GpuColorAttachment(
    GpuTextureViewHandle View,
    GpuTextureViewHandle ResolveView,
    GpuLoadOp LoadOp,
    GpuStoreOp StoreOp,
    GpuClearColor ClearColor);

public readonly record struct GpuDepthStencilAttachment(
    GpuTextureViewHandle View,
    GpuLoadOp DepthLoadOp,
    GpuStoreOp DepthStoreOp,
    float ClearDepth,
    GpuLoadOp StencilLoadOp,
    GpuStoreOp StencilStoreOp,
    byte ClearStencil,
    bool ReadOnlyDepth);
```

> [!TIP]
> 在 Android Vulkan（Adreno / Mali）與 iOS/macOS Apple GPU 等 Tile-Based 架構上，Depth/Stencil 與 MSAA Color Attachment 若僅於單一 RenderPass 內使用，標記 `TransientMemoryless` 搭配 `StoreOp = DontCare` 可將緩衝完全留在晶片內 SRAM，避免回寫 DRAM 造成頻寬瓶頸與發熱。

---

## 5. 現代可自訂管線（`GpuRenderGraph`）與傳統管線門面（`LegacyPipelineContext`）

### 5.1 `GpuRenderGraph`（現代宣告式 DAG 管線）

`GpuRenderGraph` 為完全無閉包、穩態 `0 B` GC 的可自訂渲染圖核心，內部僅重用預配陣列與 `Reset()` 歸零計數：

1. **防 Roslyn Closure Hoisting 設計**：所有 `Add*Pass<TData>` 僅接受值型別 `in TData where TData : unmanaged` 與 **`static` 委派／`delegate*` 函式指標**，編譯期阻絕捕獲 `this` 或區域變數產生 DisplayClass。
2. **五步生命週期**：
   - `ImportTexture` / `ImportBuffer`：匯入外部長生命週期或 SwapChain BackBuffer，宣告 `initialState` 與 `finalState`。
   - `CreateTransientTexture` / `CreateTransientBuffer`：宣告暫態資源（自動推導 `TransientMemoryless` 與物理記憶體別名重用 **Memory Aliasing**）。
   - `AddGraphicsPass<TData>` / `AddComputePass<TData>` / `AddTransferPass<TData>`：透過 `GpuRenderGraphBuilder` 宣告 `Read` / `Write` 資源依賴邊。
   - `Compile()`：依序執行 **(1) 拓樸排序 → (2) Dead-Pass Culling（裁剪無輸出依賴之冗餘 Pass）→ (3) 資源生命週期 `[firstPass, lastPass]` 與 Aliasing 配置 → (4) 自動合成最小集 `PipelineBarrier` / `ImageLayout` 轉換 → (5)（選配）Async Compute 跨佇列 Fence 排程**。
   - `Execute(GpuDevice, ref GpuCommandEncoder)`：批次錄製至底層 CommandEncoder。
3. **專家逃生艙**：使用者隨時可繞過 `GpuRenderGraph`，直接呼叫 `GpuCommandEncoder` 與手動 `PipelineBarrier` 實現高度客製化演算法。

```csharp
// 使用者自訂 Forward/Deferred/2D+3D 管線（穩態 0 B GC，無任何閉包捕獲）
graph.Reset(device);
RgTextureId backBuffer = graph.ImportTexture(swapChain.CurrentTexture, GpuResourceState.Present, GpuResourceState.Present);
RgTextureId depth = graph.CreateTransientTexture(new GpuTextureDesc(w, h, GpuFormat.D32Float, GpuTextureUsage.DepthStencilAttachment | GpuTextureUsage.TransientMemoryless));
RgTextureId gAlbedo = graph.CreateTransientTexture(new GpuTextureDesc(w, h, GpuFormat.Rgba8Unorm, GpuTextureUsage.ColorAttachment | GpuTextureUsage.Sampled));
RgTextureId litOut = graph.CreateTransientTexture(new GpuTextureDesc(w, h, GpuFormat.Rgba16Float, GpuTextureUsage.Storage | GpuTextureUsage.Sampled));

graph.AddGraphicsPass("GBuffer", in gbufferData, static (in GBufferData d, ref GpuRenderGraphBuilder b) =>
{
    b.WriteColor(0, gAlbedo, GpuLoadOp.Clear, GpuStoreOp.Store);
    b.WriteDepth(depth, GpuLoadOp.Clear, GpuStoreOp.DontCare);
}, static (in GBufferData d, in GpuRenderGraphResources res, ref GpuRenderPassEncoder pass) =>
{
    pass.SetPipeline(d.Pso);
    pass.SetBindGroup(0, d.FrameGroup);
    pass.DrawIndexedIndirect(d.IndirectArgs, 0, d.DrawCount, 20);
});

graph.AddComputePass("DeferredLight", in lightData, static (in LightData d, ref GpuRenderGraphBuilder b) =>
{
    b.ReadTexture(gAlbedo);
    b.WriteStorageTexture(litOut);
}, static (in LightData d, in GpuRenderGraphResources res, ref GpuComputePassEncoder pass) =>
{
    pass.SetPipeline(d.ComputePso);
    pass.Dispatch((d.Width + 7) / 8, (d.Height + 7) / 8, 1);
});

graph.AddGraphicsPass("CompositeAnd2DHud", in hudData, static (in HudData d, ref GpuRenderGraphBuilder b) =>
{
    b.ReadTexture(litOut);
    b.WriteColor(backBuffer, GpuLoadOp.DontCare, GpuStoreOp.Store);
}, static (in HudData d, in GpuRenderGraphResources res, ref GpuRenderPassEncoder pass) =>
{
    // 合成 3D 畫面並疊加 Morion 2D FrameCanvas UI/圖表層
    pass.SetPipeline(d.CompositePso);
    pass.Draw(3);
});

graph.Compile();
graph.Execute(device, ref encoder);
```

### 5.2 `LegacyPipelineContext`（傳統狀態式管線門面）

提供熟悉傳統 OpenGL / Direct3D 11 狀態機模式的開發者極簡介面，底層完全重用同一套 `GpuDevice` 與 PSO 核心：

- **主要 API**：`Begin(in GpuRenderTarget target)`、`SetShader(vs, ps)`、`SetVertexLayout(in GpuVertexLayoutDesc)`、`SetBlend(in GpuBlendState)`、`SetDepthStencil(in GpuDepthStencilState)`、`SetRasterizer(in GpuRasterizerState)`、`SetUniform<T>(uint binding, in T data) where T : unmanaged`、`SetTexture(uint binding, GpuTextureViewHandle view, GpuSamplerHandle sampler)`、`Draw(...)`、`DrawIndexed(...)`、`End()`。
- **內部零配置機制**：
  - 所有管線狀態打包為固定大小 **`readonly struct LegacyStateKey`（`<= 64 B`，`unmanaged`）**。
  - 預配開放定址雜湊表將 `LegacyStateKey` 快取至已編譯之 `GpuGraphicsPipelineHandle`（命中時 **`0 B` GC**）。
  - `SetUniform<T>` 寫入每幀預配的 **Transient Dynamic UBO Ring**；`SetTexture` 寫入預配的 **Transient BindGroup Ring**。
  - `End()` 自動結束預設 RenderPass 並提交至 `GraphicsQueue`，不要求使用者手動處理 Barrier 或 DescriptorSet。

### 5.3 單幀零 GC 執行時序圖

```mermaid
sequenceDiagram
    participant App as 使用者迴圈
    participant RG as GpuRenderGraph
    participant Pool as CommandPool (Per-Thread)
    participant Enc as GpuCommandEncoder (ref struct)
    participant Q as GpuQueue
    participant SC as GpuSwapChain
    participant Del as DeferredDeletionQueue

    App->>Del: BeginFrame() 依 Fence 完成值批次回收過期資源
    App->>SC: AcquireNextTexture() (0 B)
    App->>RG: Reset() + Import/Transient + Add*Pass (static 回呼)
    App->>RG: Compile() (DAG 排序 / Culling / Aliasing / 自動 Barrier)
    App->>Pool: AcquireEncoder() (重用本幀 CommandAllocator)
    Pool-->>Enc: 回傳 readonly ref struct Encoder
    RG->>Enc: 平行或序列錄製 RenderPass / ComputePass / Barrier
    Enc->>Q: Finish() -> SubmitAndSignal(cmdBufs, frameFence, N)
    Q->>SC: Present() (零回讀直出)
    App->>Del: EndFrame() 推進 FrameRing 索引 (N+1) % 3
```

---

## 6. 統一著色系統 `MorionSL`、純 C# 五目標編譯器與 `SourceGen`

### 6.1 雙軌著色器輸入

1. **統一跨平台語言 `MorionSL`（`.mgsl`）**：單份原始碼透過純 C# 編譯器同時產出五種目標（SPIR-V 1.0/1.3 Binary、HLSL SM 5.1/5.0、MSL 2.1/2.4、GLSL 450 Core、SIMD VM Bytecode）。
2. **原生位元組碼／原碼直通（`GpuShaderSource`）**：支援直接傳入預編譯 `SpirV`、`Dxbc`、**離線已簽章之 SM 6.x `Dxil`**、`Hlsl`、`Msl`、`Glsl450`。
   - **關鍵工程原因**：零售版 Windows（未開啟 Developer Mode）的 D3D12 Runtime 會拒絕未經微軟閉源 `dxil.dll` 簽章的 DXIL。執行期零相依基準固定為 **HLSL SM 5.1 DXBC（呼叫 Windows 內建 `d3dcompiler_47.dll`）**；若進階使用者需要 Wave Intrinsics / Mesh Shaders / DXR，可透過離線 `dxc` 編譯後由 `Dxil` 直通載入，維持 Morion **0 捆綁 DLL** 的底線。

### 6.2 `MorionSL` 核心語言規格（WGSL 風格 × 顯式 BindGroup 對齊）

> [!NOTE]
> **什麼是 WGSL？為何作為 `MorionSL` 的參考基底？**
> **WGSL（WebGPU Shading Language）** 是由 W3C 制定的現代跨平台著色語言，專為同時乾淨地對應 **Vulkan SPIR-V、Direct3D HLSL 與 Apple Metal MSL** 而設計。相較傳統 GLSL/HLSL，它具備四個對 Morion 極關鍵的優勢：
> 1. **語法現代且明確**：使用 `fn`、`struct` 與明確位元寬度型別（`f32`、`u32`、`vec4<f32>`、`mat4x4<f32>`）。
> 2. **原生對齊現代 RHI 綁定模型**：直接以 `@group(0) @binding(0)` 對應 Vulkan `DescriptorSet`、D3D12 `spaceN` 與 Metal `ArgumentBuffer`，且 `@vertex` / `@fragment` / `@compute` 可寫在同一檔案中共享 `struct`。
> 3. **無 C 前置處理器地雷與強制結構化控制流**：沒有 `#define` 巨集污染與非結構化跳轉，讓 Morion 的**純 C# SPIR-V Binary 編譯器**解析最乾淨、出錯率最低。
> 4. **前端語法與底層 IR 完全解耦**：本規格書以 WGSL 風格為預設語法範例，但底層編譯器核心為語言無關的 **`Structured SSA IR`**——若團隊更習慣 **HLSL/C 風格**（`float4` + `[group(0), binding(0)]`）或 **純 C# DSL（SourceGen）**，皆可替換或並存為前端；且上層 **材質節點 UI（`Morion.Engine.MaterialGraph`）** 也將直接產出同一個 `Structured SSA IR`。

| 類別 | 規格定義 |
| :--- | :--- |
| **純量與向量型別** | `bool`, `i32`, `u32`, `f32`, `vec2<T>`, `vec3<T>`, `vec4<T>`（支援別名 `float2/3/4`, `int2/3/4`, `uint2/3/4`） |
| **矩陣與陣列** | `mat2x2<f32>`, `mat3x3<f32>`, `mat4x4<f32>`（別名 `float2x2/3x3/4x4`）、固定陣列 `array<T, N>`、執行期大小 SSBO 陣列 `array<T>` |
| **資源與取樣器型別** | `texture_2d<f32>`, `texture_2d_array<f32>`, `texture_cube<f32>`, `texture_3d<f32>`, `texture_storage_2d<format, access>`, `sampler`, `sampler_comparison`, `binding_array<texture_2d<f32>>`（Bindless 需 `ModernExplicit`） |
| **綁定與空間修飾詞** | `@group(0..3) @binding(0..N)`、`var<uniform>`、`var<storage, read>`、`var<storage, read_write>`、`@push_constant var<push_constant>` |
| **入口點與內建語意** | `@vertex`, `@fragment`, `@compute @workgroup_size(x, y, z)`, `@location(N)`, `@builtin(vertex_index / instance_index / position / front_facing / global_invocation_id / local_invocation_id / workgroup_id)` |
| **記憶體佈局規則** | Uniform 嚴格 **`std140`**；Storage 嚴格 **`std430`**；PushConstant 上限 **`128 B`**（緊湊 4B / 16B 對齊，靜態檢查超限即編譯失敗） |

**完整 `MorionSL` 範例（Vertex + Fragment + Compute 同檔）**：

```wgsl
struct FrameUniforms {
    view_proj : mat4x4<f32>,
    camera_pos : vec4<f32>,
};

struct DrawPush {
    model : mat4x4<f32>,
};

struct VsOut {
    @builtin(position) pos : vec4<f32>,
    @location(0) uv : vec2<f32>,
    @location(1) world_normal : vec3<f32>,
};

@group(0) @binding(0) var<uniform> frame : FrameUniforms;
@group(1) @binding(0) var albedo_tex : texture_2d<f32>;
@group(1) @binding(1) var albedo_samp : sampler;
@group(2) @binding(0) var<storage, read_write> out_buf : array<vec4<f32>>;
@push_constant var<push_constant> push : DrawPush;

@vertex
fn vs_main(@location(0) pos : vec3<f32>, @location(1) nrm : vec3<f32>, @location(2) uv : vec2<f32>) -> VsOut {
    var o : VsOut;
    let world_pos = push.model * vec4<f32>(pos, 1.0);
    o.pos = frame.view_proj * world_pos;
    o.uv = uv;
    o.world_normal = normalize((push.model * vec4<f32>(nrm, 0.0)).xyz);
    return o;
}

@fragment
fn fs_main(in : VsOut) -> @location(0) vec4<f32> {
    let base_col = textureSample(albedo_tex, albedo_samp, in.uv);
    let ndl = max(dot(normalize(in.world_normal), normalize(vec3<f32>(0.4, 0.8, 0.5))), 0.15);
    return vec4<f32>(base_col.rgb * ndl, base_col.a);
}

@compute @workgroup_size(8, 8, 1)
fn cs_main(@builtin(global_invocation_id) gid : vec3<u32>) {
    let idx = gid.y * 256u + gid.x;
    out_buf[idx] = vec4<f32>(f32(gid.x) / 255.0, f32(gid.y) / 255.0, 0.5, 1.0);
}
```

### 6.3 純 C# 五目標編譯管線（`0` 外部 DLL）

```text
MorionSL 原始碼
  └─▶ Lexer (Zero-Regex / Span<char>)
        └─▶ Parser (AST + 精準行欄 Span 診斷)
              └─▶ Semantic & Layout Analyzer (std140/std430 偏移 + ShaderReflectionData)
                    └─▶ Structured SSA IR (保留 If/Loop/Switch 邊界 + 型別/常數去重)
                          ├─▶ 1. SpirvBinaryEmitter  (SPIR-V 1.0/1.3 uint[] → Vulkan 1.1+)
                          ├─▶ 2. HlslEmitter         (SM 5.1 spaceN / SM 5.0 → D3D12 / D3D11)
                          ├─▶ 3. MslEmitter          (MSL 2.1/2.4 → Metal 2/3)
                          ├─▶ 4. GlslEmitter         (#version 450 core → OpenGL 4.5)
                          └─▶ 5. SoftShaderEmitter   (SIMD SoA VM → Software SIMD)
```

| Emitter | 關鍵輸出規格與 BindGroup / PushConstant 映射 | 系統編譯與快取 |
| :--- | :--- | :--- |
| **`SpirvBinaryEmitter`** | 純 C# 直接輸出合規 SPIR-V 1.0/1.3 `uint[]`（Header、Capability、`GLSL.std.450` ExtInst、Logical GLSL450 MemoryModel、EntryPoint、ExecutionMode、Decorations `DescriptorSet`/`Binding`/`Offset`/`ArrayStride`/`MatrixStride`/`Block`、Structured CFG `OpSelectionMerge`/`OpLoopMerge`、Type/Constant Deduplication、`OpSampledImage` 組合）。**CI 必呼叫官方 `spirv-val` 驗證所有測試著色器**（僅 CI 測試工具，絕不打包進發行 DLL）。 | 免執行期編譯（直接餵入 `vkCreateShaderModule`） |
| **`HlslEmitter`** | **D3D12 (SM 5.1)**：`register(b/t/u/s{binding}, space{group})`，Unbounded Bindless 輸出 `Texture2D g_Tex[] : register(t0, space2)`；PushConstant 對應 `cbuffer PushConstants : register(b0, space15)`。<br>**D3D11 (SM 5.0)**：靜態確定性平坦槽位 `flatSlot = groupOffset + binding`。 | 呼叫 Windows 內建 `d3dcompiler_47.dll` + 內容雜湊 Bytecode 快取 |
| **`MslEmitter`** | 依 `(group, binding)` 靜態展開至 `[[buffer(N)]]`, `[[texture(N)]]`, `[[sampler(N)]]` 或 Argument Buffer `struct`；PushConstant 固定映射至高槽位（透過 `setVertexBytes`/`setFragmentBytes`/`setBytes` 直推）。 | 呼叫 macOS/iOS 系統 `Metal.framework` `newLibraryWithSource` + 快取 |
| **`GlslEmitter`** | 輸出 **`#version 450 core`**（無 GLES 3.0 `highp/mediump` 負擔），靜態平坦 `layout(binding = globalSlot)`、`std430` SSBO、`std140` UBO；PushConstant 映射至保留 UBO Slot `0`（零字串查詢）。 | 驅動內建 `glCompileShader` + `GL_ARB_get_program_binary` 快取 |
| **`SoftShaderEmitter`** | 擴充現有 [RuntimeShader.BytecodeCompiler.cs](../../src/Morion.Graphics/Shaders/RuntimeShader.BytecodeCompiler.cs) 與 `SoaVm`，輸出 8/16-wide SIMD 暫存器執行計畫，支援 `VS` / `FS` / `CS` 向量化執行。 | 純託管記憶體執行（零外部編譯器） |

### 6.4 `MorionShaderGenerator`（Roslyn `IIncrementalGenerator`）

- 掃描標記 `[MorionShader("path.mgsl")]` 之 `partial` 型別與 `.mgsl` `AdditionalTexts`。
- **增量快取紀律**：管線階段嚴格僅傳遞具值相等性的 `readonly record struct` 模型（**禁存 `ISymbol`、`SyntaxNode`、`Compilation`**）；語法／佈局／PushConstant 超限違規直接回報編譯錯誤 `MORIONGPU001..020`。
- **編譯期產出物**：
  1. 預編譯嵌入 RVA `ReadOnlySpan<byte>` 之 **SPIR-V Binary** 與 UTF-8 HLSL / MSL / GLSL 字面常數（啟動 **0 解析耗時、0 反射**）。
  2. 精確對齊之 `[StructLayout(LayoutKind.Explicit)]` `unmanaged` Uniform / PushConstant C# Struct。
  3. 靜態 `GpuBindGroupLayoutDesc` 與 `GpuVertexLayoutDesc` 描述常數。

---

## 7. 六大後端底層實作規格矩陣

### 7.1 後端核心技術對照表

| 後端 | 系統原生庫（0 外部 DLL） | 復用／擴充現有檔案 | 關鍵 BIND / 同步 / VRAM 策略 |
| :--- | :--- | :--- | :--- |
| **1. Direct3D 12**<br>（Win 現代主力） | `d3d12.dll`、`dxgi.dll`、`d3dcompiler_47.dll` | [D3D12VideoInterop.cs](../../src/Morion.Graphics.Hardware/Interop/D3D12VideoInterop.cs)、[D3D12SharedVideoContext.cs](../../src/Morion.Graphics.Hardware/Video/D3D12SharedVideoContext.cs) | Root Signature 1.1（Root Constants 128B + 4 組 Descriptor Tables + Sampler Heap）；TLSF `ID3D12Heap` Placed Resources Sub-allocator；`ID3D12Fence` Timeline；WARP CI 驗證。SM 5.1 DXBC 零相依上限，SM 6.x 走離線簽章 DXIL 直通。 |
| **2. Vulkan 1.1+**<br>（Win/Linux/Android 現代主力） | `vulkan-1.dll` / `libvulkan.so.1` / `libvulkan.so` | [LinuxVulkanInterop.cs](../../src/Morion.Graphics.Hardware/CrossPlatform/LinuxVulkanInterop.cs)、[LinuxVulkanInterop.Pipeline.cs](../../src/Morion.Graphics.Hardware/CrossPlatform/LinuxVulkanInterop.Pipeline.cs)、[LinuxVulkanDevice.cs](../../src/Morion.Graphics.Hardware/CrossPlatform/LinuxVulkanDevice.cs) | 原生 4 Descriptor Sets + `vkCmdPushConstants`；TLSF `VkDeviceMemory` Sub-allocator（避開 `maxMemoryAllocationCount` 上限）；保留 `VkRenderPass` 支援 TBDR `LAZILY_ALLOCATED`（選配 `VK_KHR_dynamic_rendering`）；WSI（Win32/Xlib/Wayland/Android `ANativeWindow` + `PreTransform`）；`VkPipelineCache`；負高度 Viewport。 |
| **3. Metal 2 / 3**<br>（macOS/iOS 現代主力） | `Metal.framework`、`QuartzCore.framework`、`libobjc.A.dylib` | [MacOsMetalNativeBridge.cs](../../src/Morion.Graphics.Hardware/CrossPlatform/MacOsMetalNativeBridge.cs)、[MacOsMetalPipeline.cs](../../src/Morion.Graphics.Hardware/CrossPlatform/MacOsMetalPipeline.cs) | 純 `objc_msgSend`（嚴格區分 arm64 AAPCS64 與 x86_64 SysV ABI，零 C-Shim）；`MTLHeap` Sub-allocator；`MTLArgumentEncoder`；`setVertexBytes`/`setFragmentBytes` 對應 PushConstants；`CAMetalLayer`；`StorageModeMemoryless` + Apple Silicon `Shared` / Intel `Managed` 雙路徑；CI 採 GitHub Actions `macos-15` 實機驗證。 |
| **4. Direct3D 11**<br>（Win 傳統 + 2D 零複製） | `d3d11.dll`、`dxgi.dll`、`d3dcompiler_47.dll` | [D3D11BatchInterop.cs](../../src/Morion.Graphics.Hardware/Interop/D3D11BatchInterop.cs)、[D3D11Batch2DPipeline.cs](../../src/Morion.Graphics.Hardware/D3D11Batch2DPipeline.cs) | 補齊 InputLayout / VBO / IBO / DSV / UAV / CS 5.0 / Indirect Draw；Shadow State Cache 消除冗餘綁定；`System.Threading.Lock` 保護 Immediate Context；**與現有 [D2D1HardwareGraphicsBackend.cs](../../src/Morion.Graphics.Hardware/D2D1HardwareGraphicsBackend.cs) 共享同一 `ID3D11Device` 與 DXGI Surface 達成 2D+3D 零複製合成**。 |
| **5. Desktop OpenGL 4.5 Core**<br>（Win/Linux 傳統） | Win: `opengl32.dll` (WGL + `WGL_ARB_create_context`)<br>Linux: `libEGL.so.1` + `libOpenGL.so.0` / `libGL.so.1` | —（全新獨立乾淨實作，不混入 GLES 3.0 舊碼） | 強制 **4.5 Core + DSA** + `glClipControl(GL_UPPER_LEFT, GL_ZERO_TO_ONE)` + `layout(binding=N)` + `std430` SSBO + Compute + `ARB_buffer_storage` 持續映射 Upload Ring；CPU 側命令緩衝支援多執行緒錄製 → Context 執行緒重播 + Shadow State Cache。 |
| **6. Software SIMD**<br>（全平台回退 + 黃金基準） | 無（100% 純託管 C#） | [RuntimeShader.BytecodeCompiler.cs](../../src/Morion.Graphics/Shaders/RuntimeShader.BytecodeCompiler.cs) | 四階梯 SIMD 分派（`Avx512F → Avx2+Fma → Vector128<T> → Scalar`，遵循 `[AggressiveOptimization]` 與 `NoInlining` 冷尾端規則）；Tile-Based Binning（`16×16` / `32×32` 條帶無競爭平行，每核私有 `<= 32 KB` L1D Z-Buffer）+ `SoaVm` 向量化 VS/FS/CS。 |

### 7.2 平台自動選用優先序（`GpuBackendKind.Auto`）

| 作業系統 | 預設優先順序（不可用時自動平滑降級） |
| :--- | :--- |
| **Windows** | `Direct3D 12` → `Vulkan 1.1+` → `Direct3D 11` → `OpenGL 4.5 Core` → `Software SIMD` |
| **Linux** | `Vulkan 1.1+` → `OpenGL 4.5 Core` → `Software SIMD` |
| **Android** | `Vulkan 1.1+` → `Software SIMD`（不支援 GLES 3.0） |
| **macOS / iOS** | `Metal 2/3` → `Software SIMD` |

---

## 8. 視窗零回讀呈現與既有 Morion 2D 生態雙向互通

### 8.1 打破 CPU Readback 呈現瓶頸

現有 2D 路徑 [IMorionSurfaceHost.cs](../../src/Morion.Graphics/Views/IMorionSurfaceHost.cs)、[Win32HwndSurfacePresenter.cs](../../src/Morion.Graphics.Views.Native/Win32HwndSurfacePresenter.cs)、[MorionWpfView.cs](../../src/Morion.Graphics.Views.WindowsDesktop/MorionWpfView.cs) 與 [AndroidNativeWindowSurfacePresenter.cs](../../src/Morion.Graphics.Views.Native/AndroidNativeWindowSurfacePresenter.cs) 以 `TryCopyRgba → Present(byte[])` 為主，高幀率 3D 必遭遇 PCIe 回讀停頓。新 RHI 另設零回讀 `GpuSwapChain` 通道，透過 `GpuSurfaceDescriptor` 描述目標：

| 原生視窗／UI 宿主 | 零回讀 SwapChain 實作方案 |
| :--- | :--- |
| **Win32 HWND / WinForms** | DXGI `CreateSwapChainForHwnd`（D3D12/D3D11）、`VK_KHR_win32_surface`（Vulkan）、WGL（OpenGL 4.5） |
| **WinUI 3 `SwapChainPanel`** | 擴充 [WinUiSwapChainBridge.cs](../../src/Morion.Graphics.Views.Native/WinUiSwapChainBridge.cs) 支援 D3D12 `ID3D12CommandQueue` 與 D3D11 `ID3D11Device` 直綁 `ISwapChainPanelNative` |
| **WPF (`MorionWpfGpuView`)** | 提供雙模式：(1) **`D3DImage` 模式**（DXGI Shared Surface / `D3D11On12`，保留完整 WPF Airspace 疊加能力）；(2) **`HwndHost` 模式**（直掛 SwapChain，極致零複製低延遲） |
| **Linux X11 / Wayland** | `VK_KHR_xlib_surface` / `VK_KHR_wayland_surface` 或 `eglCreateWindowSurface` |
| **Android `ANativeWindow`** | `VK_KHR_android_surface`（內建 `SurfaceTransform` 查詢與自動旋轉矩陣輔助，避免 SurfaceFlinger 額外合成開銷） |
| **macOS / iOS** | `CAMetalLayer`（純 `objc_msgSend` 取得 `nextDrawable`） |

### 8.2 2D ↔ 3D 雙向互通契約

- **3D → 2D**：離屏 RenderTarget 可透過共享紋理句柄或零配置 `TryReadTextureInto(tex, span, info, rowBytes)` 直接寫入 `Pixmap`，無縫銜接 `FrameCanvas`、`LayeredDocument`、`ImageCodec`（PNG/JPEG/AVIF/JXL/PSD）與 `VideoWriter`。
- **2D → 3D**：提供 `Morion2DOverlayPass` 掛入 `GpuRenderGraph`（D3D11 同裝置直接零複製取樣 `ID2D1Bitmap` / DXGI Texture；D3D12/Vulkan/Metal 透過共享句柄或雙緩衝 Staging Ring 高速上傳 2D 向量 UI、`Morion.Graphics.Charts` 圖表與 OpenType 文字層）。

---

## 9. 記憶體紀律、並發安全、錯誤契約與 NativeAOT 護欄

### 9.1 VRAM Sub-Allocator（TLSF）與 Frame-in-Flight Ring（`N = 3`）

- **Sub-Allocator 必要性**：避免觸頂 Vulkan `maxMemoryAllocationCount`（常見 `4096`）與 D3D12 `CreateCommittedResource` 的 `64 KB` 對齊碎片與延遲。
- **統一 TLSF 演算法**（純託管 `unmanaged` 陣列實作，零 GC）：管理大型 `ID3D12Heap`、`VkDeviceMemory` 與 `MTLHeap` 區塊（預設 `64 MB` Block，超大型單資源直配獨立塊）；嚴格對齊 ConstantBuffer（`256 B`）、Storage Buffer（`16 B` / `256 B`）與各後端 Texture Alignment 需求。
- **Frame-in-Flight Ring（預設 `N = 3`，可設 `2` 或 `3`）**：每幀槽位持有獨立 `CommandPool/Allocator`、Persistent Upload Ring Buffer、Dynamic UBO Ring 與 Transient BindGroup Pool；Fence 完成後直接 `Reset` 偏移至 `0`（`0 B` GC）。
- **大資產主機端暫存**：凡 `>= 85,000 B`（LOH 門檻）的著色器快取、頂點／貼圖中繼與 Readback Staging 緩衝，一律配置於 **64-byte 對齊 `NativeMemory.AlignedAlloc`**，嚴禁長期以 `byte[]` 駐留託管堆積或長期 `GCHandleType.Pinned`。

### 9.2 資源追蹤與異常安全收尾

延伸現有 [NativeMemoryPressureTracker.cs](../../src/Morion.Graphics.Hardware/Interop/NativeMemoryPressureTracker.cs) 建立 `GpuMemoryAccounting`：

- 原子追蹤：`ActiveNativeBlocks`、`ActiveGpuResources`、`TrackedVramBytes`、`LeakedFinalizerBlocks`。
- 以 `Interlocked` 配對冪等呼叫 `GC.AddMemoryPressure` / `GC.RemoveMemoryPressure`。
- **異常安全收尾**：`Dispose()` 內前置 `WaitIdle()` / `Synchronize()` 強制包在 `try/finally` 中，確保原生句柄與 VRAM 必釋放；建構子中途失敗必全量回滾已建立資源；Finalizer 嚴禁搶鎖或存取託管／UI 物件。

### 9.3 零配置錯誤契約

```csharp
public enum GpuErrorCode : ushort
{
    Ok = 0,
    InvalidHandle = 1,
    InvalidArgument = 2,
    UnsupportedFeature = 3,
    OutOfHostMemory = 4,
    OutOfVram = 5,
    DeviceLost = 6,
    SwapChainOutOfDate = 7,
    SwapChainSuboptimal = 8,
    ShaderCompileFailed = 9,
    PipelineCreateFailed = 10,
    BackendUnavailable = 11,
    Timeout = 12,
    ReadbackBufferTooSmall = 13,
}

public readonly record struct GpuResult<T>(T Value, GpuErrorCode Code, int NativeCode = 0)
{
    public bool IsSuccess => Code == GpuErrorCode.Ok;
}
```

- 熱路徑與常規可預期失敗（如 `SwapChainOutOfDate`、`OutOfVram`、`UnsupportedFeature`）**嚴禁 `throw`**，一律回傳 `GpuErrorCode` / `GpuResult<T>`。
- 錯誤字串僅於 Cold Path 診斷物件 `GpuError` 組裝；不可恢復前置條件抽至 `[DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]` ThrowHelper 保熱方法內聯。

### 9.4 並發原語與防退化規範

- 互斥鎖一律採 **`System.Threading.Lock`**（`CS9216` Error，禁 `lock(object)`）。
- 多執行緒錄製採 **Per-Thread `GpuCommandPool`** 無鎖平行錄製；提交端於 `GpuQueue.Submit` 彙整。
- 共享熱計數器採 64-byte 快取線對齊（防 False Sharing）；計時一律用靜態 `Stopwatch.GetTimestamp()`。
- 區間檢查採減法形式（`len > buf.Length - start`），浮點數檢查採 `!float.IsFinite(x)` / `!(x > 0)` 防 `NaN` 繞過。

---

## 10. 驗證矩陣、CI 管線與 BenchmarkDotNet 驗收門檻

### 10.1 統一 RHI Conformance Test Suite（`MSTest` + `NSubstitute`）

全六大後端共用同一套契約測試（遵守 `sealed` 測試類別、`Given_When_Then` 命名、繁體中文 `/// <summary>`、嚴格單一 AAA、至少一正一反）：

- **Handle 與資源生命週期**：`default` Handle、重複 `Destroy`、過期版本 Handle 攔截、建構子中途失敗回滾、異常路徑 `ActiveNativeBlocks == 0` 與 `ActiveGpuResources == 0`。
- **管線與渲染正確性**：清屏顏色、統一 NDC（`Y↑`、`Z ∈ [0,1]`、Standard & Reversed-Z）、CW/CCW 背面剔除、Alpha Blend、Depth/Stencil、MRT（4/8 目標）、MSAA Resolve、Instancing、Texture 2D / 2DArray / Cube / Mipmap、PushConstants（含 128 B 邊界）。
- **Compute 與 Indirect 基線**：Compute SSBO 寫入與回讀、`DispatchIndirect`、`DrawIndexedIndirect`、Graphics↔Compute Barrier 讀寫相依。
- **`GpuRenderGraph` 與 `LegacyPipelineContext`**：DAG 拓樸排序、Dead-Pass Culling、Transient Memory Aliasing 結果等價、**暖機後 `// Act` 以 `GC.GetAllocatedBytesForCurrentThread()` 斷言 `0L`**。
- **著色器與 SourceGen**：CI 呼叫官方 **`spirv-val`** 100% 驗證所有 `MorionSL` 測試產出 SPIR-V；呼叫 `d3dcompiler_47` 驗證 SM 5.1/5.0 HLSL；Roslyn 雙次執行快取（`Cached`/`Unchanged`）驗證。
- **Cross-ISA 降級矩陣（`Software SIMD`）**：`DOTNET_EnableAVX512F=0` → `EnableAVX2=0` → `EnableHWIntrinsic=0` 全數與 `Scalar` 位元級或 `<= 1 LSB` 等價。

### 10.2 跨後端視覺保真度與 CI 矩陣

| 平台 / 環境 | 受測後端 | 驗收閘門 |
| :--- | :--- | :--- |
| **Windows x64**（實體 RTX 4090 + WARP） | `D3D12`、`Vulkan 1.1+`、`D3D11`、`OpenGL 4.5`、`Software SIMD` | 對照 `Software SIMD` 黃金基準：**`PSNR >= 45 dB`**、**`SSIM >= 0.995`**；`ActiveNativeBlocks == 0` |
| **WSL2 / Linux x64**（Lavapipe / llvmpipe） | `Vulkan 1.1+`、`OpenGL 4.5`、`Software SIMD` | 視覺保真度同上；`spirv-val` 100% 通過 |
| **Android API 35 / 36 模擬器**（`-gpu host`） | `Vulkan 1.1+`、`Software SIMD` | 全套 Conformance 通過 + `ANativeWindow` 呈現與 `PreTransform` 驗證 |
| **GitHub Actions `macos-15`（Apple Silicon）** | `Metal 2/3`、`Software SIMD` | 真實 Metal 離屏 RenderPass / Compute / Argument Buffer 視覺保真度通過 |
| **NativeAOT 發布冒煙測試** | 全套件與單後端裁剪組合 | `dotnet publish -c Release -r <rid> /p:PublishAot=true` 零 `IL2xxx`/`IL3xxx`/`CA1852`/`SYSLIB1054`/`CS9216` 警告 |

### 10.3 BenchmarkDotNet 雙維度評測指標

依據全域 Benchmark 評測原則（受控 Release 環境、`[MemoryDiagnoser]`、`[ThreadingDiagnoser]`、Baseline `1.00x`、P50/P95/P99 與 `Allocated`）：

1. **10,000 DrawCall 單核／多核吞吐**：`D3D12` vs `Vulkan 1.1+` vs `D3D11` vs `OpenGL 4.5`（含 `GpuRenderGraph` vs `LegacyPipelineContext` 對照）。
2. **`GpuRenderGraph` 編譯開銷**：20 / 50 / 100 Passes 拓樸排序＋Aliasing＋Barrier 合成耗時與 **`Allocated = 0 B`**。
3. **`MorionSL` 編譯與 SourceGen 冷啟動**：執行期轉譯＋SPIR-V 產出耗時 vs. RVA 預編譯零啟動耗時。
4. **TLSF Sub-allocator 壓力測試**：高頻率 64 B–16 MB 混合配置／釋放延遲與記憶體碎片率。

---

## 11. 分階段垂直切片里程碑（M1–M5）與風險登記表

### 11.1 里程碑相依圖

```mermaid
flowchart LR
    M1["M1: 核心 RHI + RenderGraph + Legacy + Software SIMD + Conformance"]
    M2["M2: MorionSL + 純 C# 五目標編譯器 (含 SPIR-V) + SourceGen"]
    M3["M3: D3D12 + Vulkan 1.1+ + Metal 2/3 現代三大主力"]
    M4["M4: D3D11 + OpenGL 4.5 + 零回讀 SwapChain + 2D 互通"]
    M5["M5: 自訂管線範本 + 全套 Benchmark 評測"]
    M6["M6+: Morion.Engine.* (ECS / Physics / Audio / MaterialGraph / Editor)"]

    M1 --> M2
    M2 --> M3
    M3 --> M4
    M4 --> M5
    M5 --> M6
```

### 11.2 里程碑交付與退出閘門

| 里程碑 | 核心交付項目 | 退出閘門 |
| :--- | :--- | :--- |
| **M1** | `Morion.Graphics.Gpu` 核心門面、Versioned Handle、`CommandEncoder`、`GpuRenderGraph`、`LegacyPipelineContext`、`SoftwareGpuBackend`（SIMD）與統一 Conformance Suite | `SoftwareGpuBackend` 100% 通過 Conformance；熱路徑 `0L` GC；Cross-ISA 通過；`PublishAot=true` 零警告 |
| **M2** | `MorionSL` 詞法／語法／語意／`std140`/`std430`、`Structured SSA IR`、純 C# 五目標 Emitter（含 **SPIR-V Binary**）、`GpuShaderSource` 直通與 `MorionShaderGenerator` | CI `spirv-val` 100% 通過；`d3dcompiler_47` 驗證 HLSL SM 5.1/5.0；SourceGen 雙次編譯快取命中 |
| **M3** | 共用 TLSF Sub-allocator、Frame Ring (`N=3`)、Deferred Deletion；`D3D12`、`Vulkan 1.1+`（Win/Linux/Android）、`Metal 2/3`（含 `macos-15` CI）併行落地 | Win (D3D12+Vulkan)、Linux (Vulkan)、Android (Vulkan)、macOS (Metal) 全部通過 `PSNR >= 45 dB` 與 `ActiveNativeBlocks == 0` |
| **M4** | `D3D11`（含 2D `D2D1` 共享零複製）與 `Desktop OpenGL 4.5 Core` 後端；Win32 / WinUI 3 / WPF / Linux / Android 零回讀 SwapChain 呈現器與 `Morion2DOverlayPass` | 全 6 後端通過同一套 Conformance；2D+3D 同幀零複製合成驗證完成；RID 自動裁剪驗證通過 |
| **M5** | 三套完全由 RHI 組裝的自訂管線範本（`ForwardPBR`、`DeferredGBuffer`、`GpuDrivenIndirect + 2D HUD`）與完整 BenchmarkDotNet 雙維度報表 | 壓測展示穩定達標，無 P99 尾端異常與記憶體洩漏 |
| **M6+** | 獨立可選之 **`Morion.Engine.*`** 生態套件群（DOP SoA `Ecs`、SIMD `Physics`、零相依系統原生 `Audio`、直出 `Structured SSA IR` 之 `MaterialGraph` 節點 UI、2D+3D 零複製 `Editor`） | 單向相依零回耦（底層 RHI 不引用任何引擎套件）；`TickAll()` 熱路徑 `0 B` GC；全套件 NativeAOT 零警告 |

### 11.3 風險登記表（Risk Register）

| # | 風險項目 | 等級 | 緩解策略 |
| :---: | :--- | :---: | :--- |
| **R1** | 純 C# `SpirvBinaryEmitter` 處理巢狀控制流（`If`/`Loop`/`Break`/`Continue`/`Switch`）易違背 SPIR-V Structured CFG 規則 | **高** | 在 `Structured SSA IR` 層直接維護 Merge/Continue 區塊樹；CI 強制以官方 `spirv-val` 對每組語法測試集與真實管線著色器把關；`MorionSL` 禁止 `goto` 與非結構化跳轉。 |
| **R2** | 零售版 Windows D3D12 拒絕未簽章 DXIL，導致無法在純託管環境動態編譯 SM 6.x | **中** | 零相依基準定錨於 Windows 系統內建 `d3dcompiler_47.dll` 支援的 **SM 5.1 DXBC**（已涵蓋 Unbounded Bindless、Async Compute、Indirect Draw）；進階需求開放 `GpuShaderSource.Dxil` 離線已簽章直通。 |
| **R3** | D3D12 / Vulkan 資源 Barrier 漏標造成競態閃爍，或過度頻繁 `vkAllocateMemory` 觸頂硬體上限 | **高** | 透過 `GpuRenderGraph` 自動推導最小集 Barrier；強制啟用 D3D12 Debug Layer 與 Vulkan Validation Layers 於 CI 測試零錯誤；統一導入 TLSF Sub-allocator 避免碎片與配額耗盡。 |
| **R4** | Android Vulkan 1.1 驅動碎片化、TBDR 頻寬過高與 `PreTransform` 旋轉開銷 | **中** | 保留 `VkRenderPass`（不強制依賴 Vulkan 1.3 Dynamic Rendering）；內建 `TransientMemoryless` 與 `DontCare` 提示；於 `GpuSwapChain` 暴露 `SurfaceTransform` 矩陣輔助；不支援 Vulkan 1.1 的裝置平滑退回 `Software SIMD`。 |
| **R5** | 本機開發環境無 macOS 主機，Metal 後端易退化為「僅編譯未實測」 | **中** | 於 `.github/workflows/ci.yml` 增設 `macos-15`（Apple Silicon）CI 作業執行真實 Metal 離屏 Conformance 與保真度比對，消除跨平台盲區。 |
| **R6** | WPF `D3DImage` 僅支援 D3D9Ex/D3D11 共享表面，與 D3D12/Vulkan/Metal 互通有 Airspace 與同步成本 | **低～中** | `MorionWpfGpuView` 明確提供雙模式：`HwndHost`（零複製直掛原生 SwapChain，極致效能）與 `D3DImage`（DXGI Shared / `D3D11On12`，保留完整 WPF 覆蓋排版能力），由使用者依場景擇一。 |

---

## 12. 最終定案紀錄（Approved Decisions）

本規格書所有關鍵架構決策皆已審閱定案（2026-12-31）：

1. **納入上層模組化遊戲引擎生態（`Morion.Engine.*`）**：規劃 `Ecs`、`Physics`、`Audio`、`MaterialGraph` 與 `Editor`，嚴格單向依賴 `Morion.Graphics.Gpu` 與 `Morion.Graphics`，不反向污染底層 RHI。
2. **傳統／軟體後端不做進階功能模擬**：`D3D11`、`OpenGL 4.5 Core` 與 `Software SIMD` 僅完整實作 `CoreBaseline`，對 `ModernExplicit` 進階功能直接回報 `false` / `GpuErrorCode.UnsupportedFeature`。
3. **`MorionSL` 採用 WGSL 風格**：以 WGSL 風格語法編譯至語言無關的 `Structured SSA IR` → 5 Emitters（SPIR-V 1.0/1.3、HLSL SM 5.1/5.0、MSL 2.1/2.4、GLSL 450 Core、SIMD SoA VM），未來 `MaterialGraph` 亦直接輸出同一個 `Structured SSA IR`。
4. **D3D12 執行期零相依邊界**：基準採 Windows 系統內建 `d3dcompiler_47.dll` 支援的 **SM 5.1 DXBC**，並開放離線已簽章 SM 6.x DXIL 直通（`GpuShaderSource.Dxil`），零捆綁任何外部 DLL。
5. **排除 GLES 3.0**：Android 僅採 **Vulkan 1.1+ → `Software SIMD`**（不另建 GLES 3.1/3.2）；OpenGL 聚焦純粹 **Desktop OpenGL 4.5 Core**（Windows / Linux）。
6. **`unsafe` 隔離政策**：`Morion.Graphics.Gpu` 僅在 `internal` `AlignedNativeBuffer.cs` 啟用 `unsafe` 以封裝 64-byte 對齊 `NativeMemory.AlignedAlloc`（滿足 `>= 85,000 B` 資產禁落 LOH 規範），公開門面與熱路徑皆維持零指標。
7. **歸檔與下一步**：已歸檔至儲存庫 `docs/architecture/RFC-001-Morion-Gpu-Rhi.md`，正式進入 **M1** 實作規劃（`Morion.Graphics.Gpu` 核心契約、`GpuRenderGraph`、`LegacyPipelineContext`、`SoftwareGpuBackend` 與 Conformance Suite）。
