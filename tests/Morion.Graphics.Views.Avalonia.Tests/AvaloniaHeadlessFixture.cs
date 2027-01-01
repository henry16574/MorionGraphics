using Avalonia;
using Avalonia.Headless;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: DoNotParallelize]

namespace Morion.Graphics.Views.Avalonia.Tests;

/// <summary>
/// 初始化 Avalonia Headless（搭配 Skia 繪圖後端）執行環境供整個測試組件共用。
/// </summary>
[TestClass]
public sealed class AvaloniaHeadlessFixture
{
    private static bool s_initialized;

    /// <summary>
    /// 在測試組件啟動時建立無頭 Avalonia 應用程式執行環境。
    /// </summary>
    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext context)
    {
        if (s_initialized) return;
        s_initialized = true;

        AppBuilder.Configure<Application>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false
            })
            .UseSkia()
            .SetupWithoutStarting();
    }
}
