using System.Diagnostics.CodeAnalysis;

namespace Morion.Graphics.Hardware;

/// <summary>
/// 硬體加速子系統之 ILLink / NativeAOT 功能開關定義；消費端可透過 MSBuild 屬性或
/// <c>RuntimeHostConfigurationOption</c> 在發佈裁剪時移除指定平台或後端程式碼。
/// </summary>
internal static class HardwareFeatureSwitches
{
    internal const string EnableHardwareAccelerationSwitch = "Morion.Graphics.Hardware.EnableHardwareAcceleration";
    internal const string EnableWindowsSwitch = "Morion.Graphics.Hardware.EnableWindows";
    internal const string EnableMacOsSwitch = "Morion.Graphics.Hardware.EnableMacOS";
    internal const string EnableLinuxSwitch = "Morion.Graphics.Hardware.EnableLinux";
    internal const string EnableLinuxVulkanSwitch = "Morion.Graphics.Hardware.EnableLinuxVulkan";
    internal const string EnableLinuxEglSwitch = "Morion.Graphics.Hardware.EnableLinuxEgl";
    internal const string EnableAndroidSwitch = "Morion.Graphics.Hardware.EnableAndroid";
    internal const string EnableAndroidVulkanSwitch = "Morion.Graphics.Hardware.EnableAndroidVulkan";
    internal const string EnableAndroidEglSwitch = "Morion.Graphics.Hardware.EnableAndroidEgl";

    [FeatureSwitchDefinition(EnableHardwareAccelerationSwitch)]
    internal static bool EnableHardwareAcceleration =>
        !AppContext.TryGetSwitch(EnableHardwareAccelerationSwitch, out bool enabled) || enabled;

    [FeatureSwitchDefinition(EnableWindowsSwitch)]
    internal static bool EnableWindows =>
        !AppContext.TryGetSwitch(EnableWindowsSwitch, out bool enabled) || enabled;

    [FeatureSwitchDefinition(EnableMacOsSwitch)]
    internal static bool EnableMacOS =>
        !AppContext.TryGetSwitch(EnableMacOsSwitch, out bool enabled) || enabled;

    [FeatureSwitchDefinition(EnableLinuxSwitch)]
    internal static bool EnableLinux =>
        !AppContext.TryGetSwitch(EnableLinuxSwitch, out bool enabled) || enabled;

    [FeatureSwitchDefinition(EnableLinuxVulkanSwitch)]
    internal static bool EnableLinuxVulkan =>
        !AppContext.TryGetSwitch(EnableLinuxVulkanSwitch, out bool enabled) || enabled;

    [FeatureSwitchDefinition(EnableLinuxEglSwitch)]
    internal static bool EnableLinuxEgl =>
        !AppContext.TryGetSwitch(EnableLinuxEglSwitch, out bool enabled) || enabled;

    [FeatureSwitchDefinition(EnableAndroidSwitch)]
    internal static bool EnableAndroid =>
        !AppContext.TryGetSwitch(EnableAndroidSwitch, out bool enabled) || enabled;

    [FeatureSwitchDefinition(EnableAndroidVulkanSwitch)]
    internal static bool EnableAndroidVulkan =>
        !AppContext.TryGetSwitch(EnableAndroidVulkanSwitch, out bool enabled) || enabled;

    [FeatureSwitchDefinition(EnableAndroidEglSwitch)]
    internal static bool EnableAndroidEgl =>
        !AppContext.TryGetSwitch(EnableAndroidEglSwitch, out bool enabled) || enabled;
}
