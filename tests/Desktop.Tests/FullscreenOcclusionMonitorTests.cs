using Sparxie.Desktop.Services;
using Xunit;

namespace Desktop.Tests;

public sealed class FullscreenOcclusionMonitorTests
{
    private static readonly ScreenRect PrimaryMonitor = new(0, 0, 1920, 1080);
    private static readonly ScreenRect SecondaryMonitor = new(1920, 0, 3840, 1080);
    private static readonly ScreenRect LauncherOnPrimary = new(320, 140, 1600, 940);
    private static readonly ScreenRect LauncherOnSecondary = new(2100, 140, 3380, 940);

    [Fact]
    public void FullscreenWindowOnSameMonitor_IsOccluded()
    {
        var occluded = FullscreenOcclusionMonitor.EvaluateOcclusion(
            targetHwnd: 100,
            foregroundHwnd: 200,
            isForegroundVisible: true,
            isForegroundMinimized: false,
            foregroundClassName: "UnityWndClass",
            foregroundRect: PrimaryMonitor,
            targetMonitorRect: PrimaryMonitor,
            targetWindowRect: LauncherOnPrimary);

        Assert.True(occluded);
    }

    [Fact]
    public void WindowedGameOnSameMonitor_IsNotOccluded()
    {
        var windowedGame = new ScreenRect(100, 100, 1380, 820);
        var occluded = FullscreenOcclusionMonitor.EvaluateOcclusion(
            targetHwnd: 100,
            foregroundHwnd: 200,
            isForegroundVisible: true,
            isForegroundMinimized: false,
            foregroundClassName: "UnityWndClass",
            foregroundRect: windowedGame,
            targetMonitorRect: PrimaryMonitor,
            targetWindowRect: LauncherOnPrimary);

        Assert.False(occluded);
    }

    [Fact]
    public void FullscreenGameOnOtherMonitor_IsNotOccluded()
    {
        var occluded = FullscreenOcclusionMonitor.EvaluateOcclusion(
            targetHwnd: 100,
            foregroundHwnd: 200,
            isForegroundVisible: true,
            isForegroundMinimized: false,
            foregroundClassName: "UnityWndClass",
            foregroundRect: PrimaryMonitor,
            targetMonitorRect: SecondaryMonitor,
            targetWindowRect: LauncherOnSecondary);

        Assert.False(occluded);
    }

    [Fact]
    public void SpanningFullscreenAcrossMonitors_IsOccluded()
    {
        var spanning = new ScreenRect(0, 0, 3840, 1080);
        var occluded = FullscreenOcclusionMonitor.EvaluateOcclusion(
            targetHwnd: 100,
            foregroundHwnd: 200,
            isForegroundVisible: true,
            isForegroundMinimized: false,
            foregroundClassName: "UnrealWindow",
            foregroundRect: spanning,
            targetMonitorRect: SecondaryMonitor,
            targetWindowRect: LauncherOnSecondary);

        Assert.True(occluded);
    }

    [Fact]
    public void SelfForegroundWindow_IsNotOccluded()
    {
        var occluded = FullscreenOcclusionMonitor.EvaluateOcclusion(
            targetHwnd: 100,
            foregroundHwnd: 100,
            isForegroundVisible: true,
            isForegroundMinimized: false,
            foregroundClassName: "WinUIDesktopWin32WindowClass",
            foregroundRect: PrimaryMonitor,
            targetMonitorRect: PrimaryMonitor,
            targetWindowRect: LauncherOnPrimary);

        Assert.False(occluded);
    }

    [Theory]
    [InlineData("Progman")]
    [InlineData("WorkerW")]
    [InlineData("Shell_TrayWnd")]
    [InlineData("Shell_SecondaryTrayWnd")]
    [InlineData("progman")]
    public void ShellWindows_AreNotTreatedAsFullscreenOcclusion(string className)
    {
        var occluded = FullscreenOcclusionMonitor.EvaluateOcclusion(
            targetHwnd: 100,
            foregroundHwnd: 200,
            isForegroundVisible: true,
            isForegroundMinimized: false,
            foregroundClassName: className,
            foregroundRect: PrimaryMonitor,
            targetMonitorRect: PrimaryMonitor,
            targetWindowRect: LauncherOnPrimary);

        Assert.False(occluded);
    }

    [Fact]
    public void InvisibleOrMinimizedForegroundWindow_IsNotOccluded()
    {
        Assert.False(FullscreenOcclusionMonitor.EvaluateOcclusion(
            targetHwnd: 100,
            foregroundHwnd: 200,
            isForegroundVisible: false,
            isForegroundMinimized: false,
            foregroundClassName: "UnityWndClass",
            foregroundRect: PrimaryMonitor,
            targetMonitorRect: PrimaryMonitor,
            targetWindowRect: LauncherOnPrimary));

        Assert.False(FullscreenOcclusionMonitor.EvaluateOcclusion(
            targetHwnd: 100,
            foregroundHwnd: 200,
            isForegroundVisible: true,
            isForegroundMinimized: true,
            foregroundClassName: "UnityWndClass",
            foregroundRect: PrimaryMonitor,
            targetMonitorRect: PrimaryMonitor,
            targetWindowRect: LauncherOnPrimary));
    }

    [Fact]
    public void BorderlessFullscreenWithinTolerance_IsOccluded()
    {
        var slightlyInset = new ScreenRect(1, 1, 1919, 1079);
        Assert.True(FullscreenOcclusionMonitor.IsFullscreenCovering(slightlyInset, PrimaryMonitor, LauncherOnPrimary));

        var taskbarVisible = new ScreenRect(0, 0, 1920, 1040);
        Assert.False(FullscreenOcclusionMonitor.IsFullscreenCovering(taskbarVisible, PrimaryMonitor, LauncherOnPrimary));
    }
}
