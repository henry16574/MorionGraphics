(() => {
  "use strict";

  const DATA = window.MORION_BENCHMARK_DATA || null;

  const I18N = {
    en: {
      pageTitle: "Benchmarks, Fidelity & Conformance — Morion Graphics v1.2.0",
      "nav.overview": "Overview",
      "nav.tutorials": "Tutorials",
      "nav.benchmarks": "Benchmarks",
      "nav.apiDocs": "API Docs",
      "nav.searchPlaceholder": "Search benchmarks, codecs...",
      "hero.eyebrow": "REPRODUCIBLE BENCHMARKS · SPEED · FIDELITY · CONFORMANCE",
      "hero.title": "Speed Benchmarks, Visual Fidelity & Standards Conformance",
      "hero.subtitle": "Measured directly via BenchmarkDotNet against SkiaSharp CPU, SkiaSharp GPU (OpenGL), Windows D2D1/WIC, and official reference decoders.",
      "kpi.speed": "Speed Benchmarks",
      "kpi.fidelity": "Fidelity Gates Passed",
      "kpi.conformance": "Public Standards Passed",
      "kpi.repro": "Reproducible CLI",
      "pillars.speed": "1. Speed Benchmarks",
      "pillars.fidelity": "2. Fidelity Verification",
      "pillars.conformance": "3. Public Standards",
      "pillars.repro": "4. Reproducible CLI",
      "speed.title": "Speed Benchmarks",
      "speed.subtitle": "Morion Software & GPU vs SkiaSharp CPU & GPU OpenGL (Ratio < 1.00 = faster than SkiaSharp CPU baseline).",
      "speed.modeAll": "All",
      "speed.modeCompared": "vs SkiaSharp",
      "speed.modeHardware": "Hardware",
      "speed.modeStandalone": "Standalone",
      "speed.searchPlaceholder": "Filter scenario or method...",
      "speed.noResults": "No matching speed benchmarks for the current filter.",
      "speed.allGroups": "All",
      "speed.baseline": "Baseline",
      "speed.faster": "faster",
      "speed.slower": "slower",
      "speed.batch224Title": "Batch Throughput: 224×224 × 10,000 Images",
      "speed.batch224Sub": "End-to-end 10,000-image resize, codec, canvas, and multi-layer compositing run from artifacts/benchmarks/results/Batch224x10000-report.md (--batch-224-10k).",
      "speed.b224Workload": "Workload",
      "speed.b224Scenario": "Scenario",
      "speed.b224Total": "Total (ms)",
      "speed.b224MsImg": "ms/img",
      "speed.b224Tp": "Throughput (img/s)",
      "speed.b224Speedup": "Speedup",
      "speed.b224Alloc": "Alloc (MB)",
      "speed.b224Gc": "GC (0/1/2)",
      "speed.wslJxlTitle": "Cross-OS Reference: JPEG XL VarDCT (Morion vs libjxl v0.7.0)",
      "speed.wslJxlSub": "Same-host WSL2 Linux Tier-1 settled measurements from artifacts/benchmarks/wsl2-jxl-vardct.json (no CLI startup or disk I/O).",
      "speed.colTask": "Task",
      "speed.colDim": "Resolution",
      "speed.colMorionMs": "Morion (ms)",
      "speed.colMorionMps": "Morion (MP/s)",
      "speed.colOfficial1t": "libjxl 1T (ms)",
      "speed.colOfficialMt": "libjxl 8T/16T (ms)",
      "speed.colVs1t": "vs 1T",
      "speed.colAlloc": "Alloc / Frame",
      "fidelity.title": "Visual & Perceptual Fidelity Verification",
      "fidelity.subtitle": "1:1 visual gates measured with PSNR, SSIM, CIEDE2000 ΔE₀₀, and Mask IoU against SkiaSharp & external renderers.",
      "fidelity.openGallery": "Visual Diff Gallery ↗",
      "fidelity.searchPlaceholder": "Filter fidelity cases...",
      "fidelity.colCase": "Case",
      "fidelity.colTarget": "Target",
      "fidelity.colStatus": "Status",
      "fidelity.colKeyMetrics": "Key Metrics",
      "fidelity.colDetails": "Measured Details",
      "fidelity.noResults": "No matching fidelity cases found.",
      "fidelity.pending": "Run --fidelity to generate artifacts/benchmarks/fidelity-report.json.",
      "conformance.title": "Public Standards Conformance",
      "conformance.subtitle": "Verified against official test vectors and external reference decoders (libjpeg-turbo, libwebp, dav1d, libde265, libjxl, Ghostscript, Edge).",
      "conformance.noResults": "No conformance suites available yet. Run --fidelity to generate artifacts/benchmarks/fidelity-report.json.",
      "conformance.reference": "Reference",
      "conformance.vectors": "vectors",
      "repro.title": "Reproduce Locally",
      "repro.subtitle": "Run verification, fidelity gates, BenchmarkDotNet suites, and regenerate docs/benchmarks-data.js from real outputs.",
      "common.copy": "Copy",
      "common.copied": "Copied!",
      "footer.copy": "Copyright (c) 2026 Morion · MITNC-1.0 License",
      "footer.benchMdEn": "BENCHMARKS.md (EN)",
      "footer.benchMdZh": "BENCHMARKS.zh-TW.md",
      "footer.readmeEn": "README (English)",
      "footer.readmeZh": "README (繁體中文)"
    },
    "zh-TW": {
      pageTitle: "效能基準、視覺保真度與公開標準 — Morion Graphics v1.2.0",
      "nav.overview": "總覽首頁",
      "nav.tutorials": "教學與遷移",
      "nav.benchmarks": "效能基準",
      "nav.apiDocs": "API 文件",
      "nav.searchPlaceholder": "搜尋基準測試、編解碼器...",
      "hero.eyebrow": "可重現效能基準 · 速度 · 保真度 · 公開標準",
      "hero.title": "速度基準、視覺保真度與公開標準一致性",
      "hero.subtitle": "以 BenchmarkDotNet 實測對比 SkiaSharp CPU、SkiaSharp GPU (OpenGL)、Windows D2D1/WIC 與官方參考解碼器。",
      "kpi.speed": "速度基準項目",
      "kpi.fidelity": "保真度硬閘門通過",
      "kpi.conformance": "公開標準套件通過",
      "kpi.repro": "一鍵重現指令",
      "pillars.speed": "1. 速度基準",
      "pillars.fidelity": "2. 保真度驗證",
      "pillars.conformance": "3. 公開標準一致性",
      "pillars.repro": "4. 重現驗證指令",
      "speed.title": "速度基準（Speed Benchmarks）",
      "speed.subtitle": "Morion 純軟體／GPU 後端對比 SkiaSharp CPU 與 GPU OpenGL（Ratio < 1.00 表示快於 SkiaSharp CPU 基準）。",
      "speed.modeAll": "全部",
      "speed.modeCompared": "對比 SkiaSharp",
      "speed.modeHardware": "含硬體加速",
      "speed.modeStandalone": "獨立測試",
      "speed.searchPlaceholder": "篩選測試場景或方法...",
      "speed.noResults": "找不到符合目前篩選條件的速度基準測試。",
      "speed.allGroups": "全部",
      "speed.baseline": "基準",
      "speed.faster": "較快",
      "speed.slower": "較慢",
      "speed.batch224Title": "批次吞吐量實測：224×224 × 10,000 張影像",
      "speed.batch224Sub": "來源為 artifacts/benchmarks/results/Batch224x10000-report.md（--batch-224-10k），涵蓋縮放、編解碼、畫布與多圖層合成。",
      "speed.b224Workload": "工作負載",
      "speed.b224Scenario": "測試場景",
      "speed.b224Total": "總耗時 (ms)",
      "speed.b224MsImg": "ms/張",
      "speed.b224Tp": "吞吐量 (img/s)",
      "speed.b224Speedup": "加速比",
      "speed.b224Alloc": "配置量 (MB)",
      "speed.b224Gc": "GC (0/1/2)",
      "speed.wslJxlTitle": "跨作業系統參考：JPEG XL VarDCT（Morion 對比 libjxl v0.7.0）",
      "speed.wslJxlSub": "來源為 artifacts/benchmarks/wsl2-jxl-vardct.json 同機 WSL2 Linux Tier-1 穩定實測（不含 CLI 啟動與磁碟 I/O）。",
      "speed.colTask": "工作項目",
      "speed.colDim": "解析度",
      "speed.colMorionMs": "Morion (ms)",
      "speed.colMorionMps": "Morion (MP/s)",
      "speed.colOfficial1t": "libjxl 單執行緒 (ms)",
      "speed.colOfficialMt": "libjxl 8T/16T (ms)",
      "speed.colVs1t": "對比單執行緒",
      "speed.colAlloc": "每幀配置",
      "fidelity.title": "視覺與感知保真度驗證",
      "fidelity.subtitle": "以 PSNR、SSIM、CIEDE2000 ΔE₀₀ 與 Mask IoU 對比 SkiaSharp 及外部渲染器之 1:1 硬閘門。",
      "fidelity.openGallery": "開啟差異熱圖畫廊 ↗",
      "fidelity.searchPlaceholder": "篩選保真度案例...",
      "fidelity.colCase": "驗證項目",
      "fidelity.colTarget": "目標規格",
      "fidelity.colStatus": "狀態",
      "fidelity.colKeyMetrics": "核心指標",
      "fidelity.colDetails": "實測數據明細",
      "fidelity.noResults": "找不到符合目前篩選條件的保真度驗證案例。",
      "fidelity.pending": "執行 --fidelity 以產生 artifacts/benchmarks/fidelity-report.json。",
      "conformance.title": "公開標準一致性（Public Standards）",
      "conformance.subtitle": "以官方一致性向量與外部參考解碼器驗證（libjpeg-turbo、libwebp、dav1d、libde265、libjxl、Ghostscript、Edge）。",
      "conformance.noResults": "尚無公開標準報告，請執行 --fidelity 產生 artifacts/benchmarks/fidelity-report.json。",
      "conformance.reference": "參考解碼器",
      "conformance.vectors": "組向量",
      "repro.title": "本地重現指令",
      "repro.subtitle": "執行功能驗證、保真度硬閘門、BenchmarkDotNet 測試，並由實測輸出重新產生本頁資料。",
      "common.copy": "複製",
      "common.copied": "已複製！",
      "footer.copy": "Copyright (c) 2026 Morion · MITNC-1.0 License",
      "footer.benchMdEn": "BENCHMARKS.md（英文）",
      "footer.benchMdZh": "BENCHMARKS.zh-TW.md（繁體中文）",
      "footer.readmeEn": "README（英文版）",
      "footer.readmeZh": "README（繁體中文）"
    }
  };

  const FIDELITY_CATS = [
    { id: "all", en: "All", zh: "全部" },
    { id: "rendering", en: "Rendering", zh: "繪圖渲染" },
    { id: "vectors", en: "Vectors", zh: "向量路徑" },
    { id: "filters", en: "Filters", zh: "濾鏡縮放" },
    { id: "codecs", en: "Codecs", zh: "影像編解碼" },
    { id: "typography", en: "Typography", zh: "文字排版" },
    { id: "documents", en: "Documents", zh: "文件匯出" },
    { id: "animation", en: "Animation", zh: "動畫" }
  ];

  const REPRO_COMMANDS = [
    {
      labelEn: "1. Build Benchmarks (Release)",
      labelZh: "1. 建置基準測試專案（Release）",
      cmd: "dotnet build .\\benchmarks\\Morion.Graphics.Benchmarks\\Morion.Graphics.Benchmarks.csproj -c Release --nologo"
    },
    {
      labelEn: "2. Run Functional Verification (--verify)",
      labelZh: "2. 執行全基準功能正確性驗證（--verify）",
      cmd: "dotnet run --project .\\benchmarks\\Morion.Graphics.Benchmarks\\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --verify"
    },
    {
      labelEn: "3. Run Fidelity & Public Standards Gates (--fidelity)",
      labelZh: "3. 執行保真度硬閘門與公開標準驗證（--fidelity）",
      cmd: "dotnet run --project .\\benchmarks\\Morion.Graphics.Benchmarks\\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --fidelity"
    },
    {
      labelEn: "4. Run BenchmarkDotNet Speed Suites (--filter *; optional MORION_AV1_BENCH_DIR for 1080p/4K AV1)",
      labelZh: "4. 執行 BenchmarkDotNet 速度基準測試（--filter *；可設 MORION_AV1_BENCH_DIR 納入 1080p/4K AV1）",
      cmd: "dotnet run --project .\\benchmarks\\Morion.Graphics.Benchmarks\\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --filter *"
    },
    {
      labelEn: "5. Run PNG 2K (2560×1440) × 50 Frames Benchmark (--png-2k-50)",
      labelZh: "5. 執行 PNG 2K（2560×1440）× 50 幀連續基準（--png-2k-50）",
      cmd: "dotnet run --project .\\benchmarks\\Morion.Graphics.Benchmarks\\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --png-2k-50"
    },
    {
      labelEn: "6. Run Batch 224×224 × 10,000 Throughput Benchmark (--batch-224-10k)",
      labelZh: "6. 執行 224×224 × 10,000 張批次吞吐量基準（--batch-224-10k）",
      cmd: "dotnet run --project .\\benchmarks\\Morion.Graphics.Benchmarks\\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --batch-224-10k"
    },
    {
      labelEn: "7. Regenerate docs/benchmarks-data.js, SVG charts & BENCHMARKS.md",
      labelZh: "7. 由實測報表重新產生 docs/benchmarks-data.js、柱狀圖與 BENCHMARKS.md",
      cmd: "powershell -ExecutionPolicy Bypass -File .\\docs\\generate-benchmarks-data.ps1"
    }
  ];

  let lang = resolveInitialLang();
  let activeSpeedGroup = "all";
  let activeSpeedMode = "all";
  let speedQuery = "";
  let activeFidelityCat = "all";
  let fidelityQuery = "";

  function resolveInitialLang() {
    const params = new URLSearchParams(window.location.search);
    const q = params.get("lang");
    if (q === "zh-TW" || q === "en") return q;
    const saved = safeGetStorage("morion.lang");
    if (saved === "zh-TW" || saved === "en") return saved;
    return "en";
  }

  function safeGetStorage(key) {
    try { return window.localStorage.getItem(key); } catch { return null; }
  }

  function safeSetStorage(key, val) {
    try { window.localStorage.setItem(key, val); } catch { /* ignore */ }
  }

  function applyTheme(theme) {
    document.documentElement.setAttribute("data-theme", theme);
    const ico = document.getElementById("themeIcon");
    if (ico) ico.textContent = theme === "dark" ? "☀" : "☾";
    safeSetStorage("morion.theme", theme);
  }

  function t(key) {
    return (I18N[lang] && I18N[lang][key]) || I18N.en[key] || key;
  }

  function escapeHtml(str) {
    return String(str == null ? "" : str)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function updateCrossLinks() {
    const q = `?lang=${lang}`;
    const map = {
      brandHomeLink: `index.html${q}`,
      navOverview: `index.html${q}`,
      navTutorials: `tutorials.html${q}`,
      navBenchmarks: `benchmarks.html${q}`,
      navApi: `api.html${q}`,
      footerOverview: `index.html${q}`,
      footerTutorials: `tutorials.html${q}`,
      footerApi: `api.html${q}`
    };
    Object.entries(map).forEach(([id, href]) => {
      const el = document.getElementById(id);
      if (el) el.setAttribute("href", href);
    });
  }

  function applyTranslations() {
    document.documentElement.lang = lang === "zh-TW" ? "zh-Hant" : "en";
    document.title = t("pageTitle");

    document.querySelectorAll("[data-i18n]").forEach((el) => {
      const key = el.getAttribute("data-i18n");
      if (key) el.textContent = t(key);
    });

    document.querySelectorAll("[data-i18n-placeholder]").forEach((el) => {
      const key = el.getAttribute("data-i18n-placeholder");
      if (key) el.setAttribute("placeholder", t(key));
    });

    const langLabel = document.getElementById("langLabel");
    if (langLabel) langLabel.textContent = lang === "zh-TW" ? "English" : "繁體中文";

    updateCrossLinks();
  }

  function renderHeroMetaAndKpis() {
    if (!DATA) return;
    const envStrip = document.getElementById("envStrip");
    const chips = [];
    const env = DATA.environment || {};
    const fEnv = (DATA.fidelity && DATA.fidelity.environment) || {};

    if (env.cpu) chips.push(env.cpu.split(",")[0]);
    if (env.os) chips.push(env.os);
    else if (fEnv.os) chips.push(fEnv.os);
    if (env.runtime) chips.push(env.runtime.split("(")[0].trim());
    else if (fEnv.runtime) chips.push(fEnv.runtime);
    if (env.bdnVersion) chips.push(env.bdnVersion);
    if (fEnv.skiaSharpVersion) chips.push(`SkiaSharp ${fEnv.skiaSharpVersion}`);
    if (env.jobConfig) chips.push(env.jobConfig);

    envStrip.innerHTML = chips.map((c, idx) =>
      `<span class="meta-chip${idx === 0 ? " accent" : ""}">${escapeHtml(c)}</span>`
    ).join("");

    // KPI 1: Speed
    const sp = DATA.speed || {};
    document.getElementById("kpiSpeedVal").textContent = `${sp.totalMeasurements || 0}`;
    document.getElementById("kpiSpeedLbl").textContent = lang === "zh-TW"
      ? `${sp.totalScenarios || 0} 場景 · ${sp.totalSuites || 0} 套件實測`
      : `${sp.totalScenarios || 0} Scenarios · ${sp.totalSuites || 0} Suites`;

    // KPI 2: Fidelity
    const fid = DATA.fidelity || {};
    const fSum = fid.summary || {};
    if (fid.available && fSum.total > 0) {
      document.getElementById("kpiFidelityVal").textContent = `${fSum.passed} / ${fSum.total} PASS`;
      document.getElementById("kpiFidelityLbl").textContent = lang === "zh-TW"
        ? `保真度硬閘門（${fSum.failed || 0} 失敗）`
        : `Fidelity Gates (${fSum.failed || 0} Fail)`;
    } else {
      document.getElementById("kpiFidelityVal").textContent = "Pending";
    }

    // KPI 3: Conformance
    const conf = DATA.conformance || {};
    if (conf.available && conf.suitesTotal > 0) {
      document.getElementById("kpiConformanceVal").textContent = `${conf.suitesPassed} / ${conf.suitesTotal} PASS`;
      document.getElementById("kpiConformanceLbl").textContent = lang === "zh-TW"
        ? `公開標準（${conf.vectorsPassed}/${conf.vectorsTotal} 向量）`
        : `Public Standards (${conf.vectorsPassed}/${conf.vectorsTotal} vectors)`;
    } else {
      document.getElementById("kpiConformanceVal").textContent = "Pending";
    }

    // Visual Diff Gallery link (only show on local file:// or when verified reachable via HEAD)
    const galleryBtn = document.getElementById("diffGalleryBtn");
    if (galleryBtn && fid.diffGalleryAvailable) {
      const href = fid.diffGalleryHref || "../artifacts/fidelity-diffs/index.html";
      if (window.location.protocol === "file:") {
        galleryBtn.setAttribute("href", href);
        galleryBtn.classList.remove("hidden");
      } else {
        fetch(href, { method: "HEAD" })
          .then((res) => {
            if (res.ok) {
              galleryBtn.setAttribute("href", href);
              galleryBtn.classList.remove("hidden");
            }
          })
          .catch(() => { /* keep hidden when gallery is not deployed */ });
      }
    }
  }

  function getGroupLabel(groupId) {
    const groups = (DATA && DATA.speed && DATA.speed.groups) || [];
    const found = groups.find((g) => g.id === groupId);
    if (!found) return groupId;
    return lang === "zh-TW" ? found.zh : found.en;
  }

  function renderSpeedCategoryPills() {
    const host = document.getElementById("speedCategoryPills");
    const scenarios = (DATA && DATA.speed && DATA.speed.scenarios) || [];
    const groups = (DATA && DATA.speed && DATA.speed.groups) || [];

    const counts = { all: scenarios.length };
    scenarios.forEach((sc) => {
      counts[sc.group] = (counts[sc.group] || 0) + 1;
    });

    const items = [{ id: "all", label: t("speed.allGroups"), count: counts.all }];
    groups.forEach((g) => {
      if (counts[g.id] > 0) {
        items.push({ id: g.id, label: lang === "zh-TW" ? g.zh : g.en, count: counts[g.id] });
      }
    });

    host.innerHTML = items.map((item) => {
      const act = item.id === activeSpeedGroup ? "active" : "";
      return `<button type="button" class="filter-pill ${act}" data-group="${escapeHtml(item.id)}">${escapeHtml(item.label)} (${item.count})</button>`;
    }).join("");

    host.querySelectorAll(".filter-pill").forEach((btn) => {
      btn.addEventListener("click", () => {
        activeSpeedGroup = btn.getAttribute("data-group") || "all";
        renderSpeedCategoryPills();
        renderSpeedBenchmarks();
      });
    });
  }

  function formatRatioBadge(row) {
    if (row.isBaseline) {
      return `<span class="ratio-badge ratio-baseline">1.00× ${escapeHtml(t("speed.baseline"))}</span>`;
    }
    if (typeof row.ratio !== "number" || !Number.isFinite(row.ratio)) {
      return `<span class="ratio-badge ratio-baseline">—</span>`;
    }
    const rText = `${row.ratio.toFixed(2)}×`;
    if (row.ratio < 0.95 && typeof row.speedup === "number" && Number.isFinite(row.speedup)) {
      const spText = row.speedup >= 10 ? `${row.speedup.toFixed(1)}×` : `${row.speedup.toFixed(2)}×`;
      return `<span class="ratio-badge ratio-fast">${rText} · ${spText} ${escapeHtml(t("speed.faster"))}</span>`;
    }
    if (row.ratio <= 1.05) {
      return `<span class="ratio-badge ratio-parity">${rText}</span>`;
    }
    return `<span class="ratio-badge ratio-slow">${rText} ${escapeHtml(t("speed.slower"))}</span>`;
  }

  function renderSpeedBenchmarks() {
    const container = document.getElementById("speedGroupsContainer");
    const emptyEl = document.getElementById("speedEmpty");
    const countEl = document.getElementById("speedCount");
    const scenarios = (DATA && DATA.speed && DATA.speed.scenarios) || [];
    const q = speedQuery.trim().toLowerCase();

    const filtered = scenarios.filter((sc) => {
      if (activeSpeedGroup !== "all" && sc.group !== activeSpeedGroup) return false;
      if (activeSpeedMode === "compared" && !sc.hasBaseline) return false;
      if (activeSpeedMode === "hardware" && !sc.hasHardware && !sc.hasSkiaGpu) return false;
      if (activeSpeedMode === "standalone" && sc.hasBaseline) return false;
      if (!q) return true;
      const hay = [
        sc.scenario,
        sc.suite,
        sc.group,
        getGroupLabel(sc.group),
        ...(sc.rows || []).map((r) => `${r.method} ${r.engineLabel}`)
      ].join(" ").toLowerCase();
      return hay.includes(q);
    });

    const totalRowsShown = filtered.reduce((acc, sc) => acc + (sc.rows ? sc.rows.length : 0), 0);
    countEl.textContent = `${filtered.length} / ${scenarios.length} (${totalRowsShown})`;

    if (filtered.length === 0) {
      container.innerHTML = "";
      emptyEl.classList.remove("hidden");
    } else {
      emptyEl.classList.add("hidden");
      container.innerHTML = filtered.map((sc) => {
        const rows = sc.rows || [];
        const validMeans = rows.map((r) => r.meanUs).filter((v) => typeof v === "number" && Number.isFinite(v) && v > 0);
        const maxMean = validMeans.length ? Math.max(...validMeans) : 1;
        const minMean = validMeans.length ? Math.min(...validMeans) : null;

        const rowsHtml = rows.map((r) => {
          const pct = (typeof r.meanUs === "number" && Number.isFinite(r.meanUs) && maxMean > 0)
            ? Math.max(2, Math.min(100, (r.meanUs / maxMean) * 100))
            : 0;
          const isWinner = sc.hasBaseline && minMean !== null && r.meanUs === minMean && r.ratio < 1.0;
          const engineClass = r.engine === "skia"
            ? "engine-skia"
            : (r.engine === "skia-gpu"
              ? "engine-skia-gpu"
              : (r.engine === "morion-hw" ? "engine-morion-hw" : "engine-morion-sw"));
          const barClass = r.engine === "skia"
            ? "bar-skia"
            : (r.engine === "skia-gpu"
              ? "bar-skia-gpu"
              : (r.engine === "morion-hw" ? "bar-morion-hw" : "bar-morion-sw"));
          const errHtml = r.errorDisplay && r.errorDisplay !== "-" ? `<span class="mean-err">± ${escapeHtml(r.errorDisplay)}</span>` : "";

          return `
            <div class="bench-row${isWinner ? " is-winner" : ""}">
              <div class="row-method-cell">
                <div class="row-method-top">
                  <span class="engine-pill ${engineClass}">${escapeHtml(r.engineLabel)}</span>
                  <span class="method-name" title="${escapeHtml(r.method)}">${escapeHtml(r.method)}</span>
                </div>
              </div>
              <div class="bar-track" aria-hidden="true">
                <div class="bar-fill ${barClass}" style="width:${pct.toFixed(1)}%"></div>
              </div>
              <div class="mean-cell" title="${escapeHtml(r.meanRaw || r.meanDisplay)}">
                ${escapeHtml(r.meanDisplay || "-")}
                ${errHtml}
              </div>
              <div class="ratio-cell">
                ${formatRatioBadge(r)}
              </div>
              <div class="alloc-cell" title="Allocated">
                ${escapeHtml(r.allocatedDisplay || "-")}
              </div>
            </div>`;
        }).join("");

        return `
          <article class="glass-card scenario-card">
            <div class="scenario-header">
              <div class="scenario-title-wrap">
                <span class="cat-badge">${escapeHtml(getGroupLabel(sc.group))}</span>
                <h3 class="scenario-name">${escapeHtml(sc.scenario)}</h3>
              </div>
              <span class="suite-tag">${escapeHtml(sc.suite)}</span>
            </div>
            <div class="scenario-rows">
              ${rowsHtml}
            </div>
          </article>`;
      }).join("");
    }

    renderBatch224Table();
    renderWslJxlTable();
  }

  function renderBatch224Table() {
    const block = document.getElementById("batch224Block");
    if (!block) return;
    const batch = DATA && DATA.speed && DATA.speed.batch224x10000;
    if (!batch || !batch.rows || batch.rows.length === 0) {
      block.classList.add("hidden");
      return;
    }

    const q = speedQuery.trim().toLowerCase();
    const showForMode = activeSpeedMode === "all" || activeSpeedMode === "compared" || (activeSpeedMode === "hardware");
    const rows = batch.rows.filter((r) => {
      if (activeSpeedMode === "hardware" && !/HwWic|Hardware/i.test(r.scenario)) return false;
      if (!q) return true;
      return `${r.workload} ${r.scenario} batch 224 10000 zero-gc`.toLowerCase().includes(q);
    });

    if (!showForMode || rows.length === 0) {
      block.classList.add("hidden");
      return;
    }

    block.classList.remove("hidden");
    const envEl = document.getElementById("batch224Env");
    if (envEl) envEl.textContent = batch.environment || "Batch 224×224 × 10,000";
    document.getElementById("batch224Body").innerHTML = rows.map((r) => {
      const total = typeof r.totalMs === "number" ? `${r.totalMs.toFixed(1)}` : "-";
      const msImg = typeof r.msPerImg === "number" ? `${r.msPerImg.toFixed(4)}` : "-";
      const tp = typeof r.throughput === "number" ? `${r.throughput.toLocaleString("en-US")}` : "-";
      const alloc = typeof r.allocMb === "number" ? `${r.allocMb.toFixed(1)}` : "-";
      const isBaseline = r.speedup === "1.00×" || r.speedup === "1.00x";
      const spVal = parseFloat(String(r.speedup || "").replace(/[^0-9.]/g, ""));
      const spClass = isBaseline ? "ratio-baseline" : (spVal > 1.05 ? "ratio-fast" : (spVal >= 0.95 ? "ratio-parity" : "ratio-slow"));
      return `
        <tr>
          <td>${escapeHtml(r.workload)}</td>
          <td><code>${escapeHtml(r.scenario)}</code></td>
          <td class="num-col"><strong>${escapeHtml(total)}</strong></td>
          <td class="num-col">${escapeHtml(msImg)}</td>
          <td class="num-col">${escapeHtml(tp)}</td>
          <td class="num-col"><span class="ratio-badge ${spClass}">${escapeHtml(r.speedup || "-")}</span></td>
          <td class="num-col">${escapeHtml(alloc)}</td>
          <td class="num-col"><code>${escapeHtml(r.gc || "-")}</code></td>
        </tr>`;
    }).join("");
  }

  function renderWslJxlTable() {
    const block = document.getElementById("wslJxlBlock");
    const wsl = DATA && DATA.speed && DATA.speed.crossOsWslJxl;
    if (!wsl || !wsl.rows || wsl.rows.length === 0) {
      block.classList.add("hidden");
      return;
    }

    const showForGroup = (activeSpeedGroup === "all" || activeSpeedGroup === "codecs-nextgen") && activeSpeedMode !== "hardware";
    const q = speedQuery.trim().toLowerCase();
    const rows = wsl.rows.filter((r) => {
      if (!q) return true;
      return `${r.task} ${r.dim} jxl vardct libjxl wsl2`.toLowerCase().includes(q);
    });

    if (!showForGroup || rows.length === 0) {
      block.classList.add("hidden");
      return;
    }

    block.classList.remove("hidden");
    document.getElementById("wslJxlEnv").textContent = wsl.environment;
    document.getElementById("wslJxlBody").innerHTML = rows.map((r) => {
      const mMs = typeof r.morionMs === "number" ? `${r.morionMs.toFixed(2)} ms` : "-";
      const mMps = typeof r.morionMps === "number" ? `${r.morionMps.toFixed(2)}` : "-";
      const o1Ms = typeof r.official1tMs === "number" ? `${r.official1tMs.toFixed(2)} ms` : "-";
      let ratioHtml = '<span class="ratio-badge ratio-baseline">—</span>';
      if (typeof r.vsOfficial1tRatio === "number" && Number.isFinite(r.vsOfficial1tRatio) && r.vsOfficial1tRatio > 0) {
        if (r.vsOfficial1tRatio < 0.95) {
          const sp = 1 / r.vsOfficial1tRatio;
          const spText = sp >= 10 ? `${sp.toFixed(1)}×` : `${sp.toFixed(2)}×`;
          ratioHtml = `<span class="ratio-badge ratio-fast">${r.vsOfficial1tRatio.toFixed(2)}× · ${spText} ${escapeHtml(t("speed.faster"))}</span>`;
        } else if (r.vsOfficial1tRatio <= 1.05) {
          ratioHtml = `<span class="ratio-badge ratio-parity">${r.vsOfficial1tRatio.toFixed(2)}×</span>`;
        } else {
          ratioHtml = `<span class="ratio-badge ratio-slow">${r.vsOfficial1tRatio.toFixed(2)}×</span>`;
        }
      }
      return `
        <tr>
          <td><code>${escapeHtml(r.task)}</code></td>
          <td>${escapeHtml(r.dim)}</td>
          <td class="num-col"><strong>${escapeHtml(mMs)}</strong></td>
          <td class="num-col">${escapeHtml(mMps)}</td>
          <td class="num-col">${escapeHtml(o1Ms)}</td>
          <td class="num-col">${escapeHtml(r.officialMtRaw || "-")}</td>
          <td class="num-col">${ratioHtml}</td>
          <td class="num-col">${escapeHtml(r.allocFrame || "-")}</td>
        </tr>`;
    }).join("");
  }

  function renderFidelityCategoryPills() {
    const host = document.getElementById("fidelityCategoryPills");
    const cases = (DATA && DATA.fidelity && DATA.fidelity.cases) || [];

    const counts = { all: cases.length };
    cases.forEach((c) => {
      counts[c.category] = (counts[c.category] || 0) + 1;
    });

    const knownIds = new Set(FIDELITY_CATS.map((c) => c.id));
    const visibleCats = FIDELITY_CATS.filter((c) => c.id === "all" || counts[c.id] > 0);
    Object.keys(counts).forEach((k) => {
      if (k !== "all" && !knownIds.has(k) && counts[k] > 0) {
        const label = k.charAt(0).toUpperCase() + k.slice(1);
        visibleCats.push({ id: k, en: label, zh: label });
      }
    });
    host.innerHTML = visibleCats.map((c) => {
      const label = lang === "zh-TW" ? c.zh : c.en;
      const act = c.id === activeFidelityCat ? "active" : "";
      return `<button type="button" class="filter-pill ${act}" data-fcat="${escapeHtml(c.id)}">${escapeHtml(label)} (${counts[c.id] || 0})</button>`;
    }).join("");

    host.querySelectorAll(".filter-pill").forEach((btn) => {
      btn.addEventListener("click", () => {
        activeFidelityCat = btn.getAttribute("data-fcat") || "all";
        renderFidelityCategoryPills();
        renderFidelityTable();
      });
    });
  }

  function getFidelityCatLabel(catId) {
    const found = FIDELITY_CATS.find((c) => c.id === catId);
    if (!found) return catId;
    return lang === "zh-TW" ? found.zh : found.en;
  }

  function renderFidelityTable() {
    const tbody = document.getElementById("fidelityBody");
    const emptyEl = document.getElementById("fidelityEmpty");
    const countEl = document.getElementById("fidelityCount");
    const fid = DATA && DATA.fidelity;
    const cases = (fid && fid.cases) || [];

    if (!fid || !fid.available || cases.length === 0) {
      tbody.innerHTML = "";
      countEl.textContent = "0";
      emptyEl.textContent = t("fidelity.pending");
      emptyEl.classList.remove("hidden");
      return;
    }

    const q = fidelityQuery.trim().toLowerCase();
    const filtered = cases.filter((c) => {
      if (activeFidelityCat !== "all" && c.category !== activeFidelityCat) return false;
      if (!q) return true;
      return `${c.name} ${c.category} ${c.target} ${c.metrics}`.toLowerCase().includes(q);
    });

    countEl.textContent = `${filtered.length} / ${cases.length}`;

    if (filtered.length === 0) {
      tbody.innerHTML = "";
      emptyEl.textContent = t("fidelity.noResults");
      emptyEl.classList.remove("hidden");
      return;
    }

    emptyEl.classList.add("hidden");
    tbody.innerHTML = filtered.map((c) => {
      const isPass = c.status === "PASS";
      const chips = [];
      if (c.psnrDisplay) chips.push(`<span class="metric-chip strong">PSNR ${escapeHtml(c.psnrDisplay)}</span>`);
      if (typeof c.ssim === "number" && Number.isFinite(c.ssim)) chips.push(`<span class="metric-chip">SSIM ${c.ssim.toFixed(5)}</span>`);
      if (typeof c.meanDeltaE2000 === "number" && Number.isFinite(c.meanDeltaE2000)) chips.push(`<span class="metric-chip">ΔE₀₀ ${c.meanDeltaE2000.toFixed(3)}</span>`);
      if (typeof c.maskIouPct === "number" && Number.isFinite(c.maskIouPct)) chips.push(`<span class="metric-chip strong">min IoU ${c.maskIouPct.toFixed(2)}%</span>`);

      return `
        <tr>
          <td>
            <span class="case-title">${escapeHtml(c.name)}</span>
            <span class="cat-badge">${escapeHtml(getFidelityCatLabel(c.category))}</span>
          </td>
          <td><span class="suite-tag">${escapeHtml(c.target || "-")}</span></td>
          <td><span class="status-badge ${isPass ? "status-pass" : "status-fail"}">${escapeHtml(c.status)}</span></td>
          <td><div class="metric-chips">${chips.length ? chips.join("") : '<span class="metric-chip">Structural / Exact</span>'}</div></td>
          <td><div class="metrics-raw">${escapeHtml(c.metrics)}</div></td>
        </tr>`;
    }).join("");
  }

  function renderConformanceGrid() {
    const grid = document.getElementById("conformanceGrid");
    const emptyEl = document.getElementById("conformanceEmpty");
    const conf = DATA && DATA.conformance;
    const suites = (conf && conf.suites) || [];

    if (!conf || !conf.available || suites.length === 0) {
      grid.innerHTML = "";
      emptyEl.classList.remove("hidden");
      return;
    }

    const q = (document.getElementById("globalSearch").value || "").trim().toLowerCase();
    const filtered = suites.filter((s) => {
      if (!q) return true;
      return `${s.name} ${s.standard} ${s.reference} ${s.metrics}`.toLowerCase().includes(q);
    });

    if (filtered.length === 0) {
      grid.innerHTML = "";
      emptyEl.classList.remove("hidden");
      return;
    }

    emptyEl.classList.add("hidden");
    grid.innerHTML = filtered.map((s) => {
      const isPass = s.status === "PASS";
      const pct = s.vectorsTotal > 0 ? Math.min(100, Math.round((s.vectorsPassed / s.vectorsTotal) * 100)) : (isPass ? 100 : 0);
      return `
        <article class="glass-card conf-card">
          <div class="conf-top">
            <div>
              <h3 class="conf-title">${escapeHtml(s.name)}</h3>
              <div class="conf-standard">${escapeHtml(s.standard)}</div>
            </div>
            <span class="status-badge ${isPass ? "status-pass" : "status-fail"}">${escapeHtml(s.status)}</span>
          </div>
          <div class="conf-meta-row">
            <span class="conf-ref">${escapeHtml(t("conformance.reference"))}: ${escapeHtml(s.reference)}</span>
            <span class="conf-vectors">${s.vectorsPassed} / ${s.vectorsTotal} ${escapeHtml(t("conformance.vectors"))}</span>
          </div>
          <div class="conf-progress-track" aria-hidden="true">
            <div class="conf-progress-fill${isPass ? "" : " fail"}" style="width:${pct}%"></div>
          </div>
          <div class="conf-metrics">${escapeHtml(s.metrics)}</div>
        </article>`;
    }).join("");
  }

  function renderReproCommands() {
    const host = document.getElementById("reproCommands");
    host.innerHTML = REPRO_COMMANDS.map((c, idx) => `
      <div class="cmd-box">
        <div class="cmd-label">${escapeHtml(lang === "zh-TW" ? c.labelZh : c.labelEn)}</div>
        <div class="cmd-row">
          <code id="reproCmd_${idx}">${escapeHtml(c.cmd)}</code>
          <button class="copy-btn" type="button" data-copy-target="reproCmd_${idx}">${escapeHtml(t("common.copy"))}</button>
        </div>
      </div>`).join("");
  }

  function copyText(text, btn) {
    const done = () => {
      if (!btn) return;
      const orig = btn.textContent;
      btn.textContent = t("common.copied");
      window.setTimeout(() => { btn.textContent = orig; }, 1400);
    };
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(text).then(done).catch(() => fallbackCopy(text, done));
    } else {
      fallbackCopy(text, done);
    }
  }

  function fallbackCopy(text, cb) {
    const ta = document.createElement("textarea");
    ta.value = text;
    ta.style.position = "fixed";
    ta.style.opacity = "0";
    document.body.appendChild(ta);
    ta.select();
    try { document.execCommand("copy"); } catch { /* ignore */ }
    document.body.removeChild(ta);
    cb();
  }

  function renderAll() {
    applyTranslations();
    renderHeroMetaAndKpis();
    renderSpeedCategoryPills();
    renderSpeedBenchmarks();
    renderFidelityCategoryPills();
    renderFidelityTable();
    renderConformanceGrid();
    renderReproCommands();
  }

  function initEvents() {
    document.getElementById("langToggle").addEventListener("click", () => {
      lang = lang === "zh-TW" ? "en" : "zh-TW";
      safeSetStorage("morion.lang", lang);
      try {
        const url = new URL(window.location.href);
        url.searchParams.set("lang", lang);
        window.history.replaceState({}, "", url.toString());
      } catch { /* ignore opaque file:// origin edge cases */ }
      renderAll();
    });

    document.getElementById("themeToggle").addEventListener("click", () => {
      const curr = document.documentElement.getAttribute("data-theme") || "dark";
      applyTheme(curr === "dark" ? "light" : "dark");
    });

    document.querySelectorAll("#speedModeSwitch .mode-btn").forEach((btn) => {
      btn.addEventListener("click", () => {
        activeSpeedMode = btn.getAttribute("data-mode") || "all";
        document.querySelectorAll("#speedModeSwitch .mode-btn").forEach((b) =>
          b.classList.toggle("active", b === btn)
        );
        renderSpeedBenchmarks();
      });
    });

    document.getElementById("speedSearch").addEventListener("input", (e) => {
      speedQuery = e.target.value || "";
      renderSpeedBenchmarks();
    });

    document.getElementById("fidelitySearch").addEventListener("input", (e) => {
      fidelityQuery = e.target.value || "";
      renderFidelityTable();
    });

    document.getElementById("globalSearch").addEventListener("input", (e) => {
      const val = e.target.value || "";
      speedQuery = val;
      fidelityQuery = val;
      document.getElementById("speedSearch").value = val;
      document.getElementById("fidelitySearch").value = val;
      renderSpeedBenchmarks();
      renderFidelityTable();
      renderConformanceGrid();
    });

    document.addEventListener("keydown", (e) => {
      if (e.key === "/" && document.activeElement && !["INPUT", "TEXTAREA"].includes(document.activeElement.tagName)) {
        e.preventDefault();
        const gs = document.getElementById("globalSearch");
        if (gs) gs.focus();
      } else if (e.key === "Escape" && document.activeElement && document.activeElement.id === "globalSearch") {
        document.activeElement.value = "";
        speedQuery = "";
        fidelityQuery = "";
        document.getElementById("speedSearch").value = "";
        document.getElementById("fidelitySearch").value = "";
        renderSpeedBenchmarks();
        renderFidelityTable();
        renderConformanceGrid();
        document.activeElement.blur();
      }
    });

    document.body.addEventListener("click", (e) => {
      const btn = e.target.closest("[data-copy-target]");
      if (!btn) return;
      const target = document.getElementById(btn.getAttribute("data-copy-target"));
      if (target) copyText(target.textContent || "", btn);
    });
  }

  function boot() {
    const savedTheme = safeGetStorage("morion.theme");
    applyTheme(savedTheme === "light" ? "light" : "dark");
    initEvents();
    renderAll();
  }

  boot();
})();
