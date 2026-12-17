using System.Runtime.InteropServices;

namespace Sparxie.Desktop.Services;

public readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>
/// 监听前台窗口切换，判断目标窗口所在显示器是否被其他全屏或无边框全屏窗口完全遮挡。
/// </summary>
public sealed partial class FullscreenOcclusionMonitor : IDisposable
{
    private const uint EventSystemForeground = 0x0003;
    private const uint WinEventOutOfContext = 0x0000;
    private const uint WinEventSkipOwnProcess = 0x0002;
    private const uint MonitorDefaultToNearest = 0x00000002;

    private static readonly HashSet<string> IgnoredShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "DV2ControlHost",
        "TopLevelWindowForOverflowXamlIsland",
    };

    private readonly nint _targetHwnd;
    private readonly Action<bool> _onOcclusionChanged;
    private WinEventDelegate? _winEventDelegate;
    private nint _hookHandle;
    private bool _disposed;

    public bool IsOccluded { get; private set; }

    public FullscreenOcclusionMonitor(nint targetHwnd, Action<bool> onOcclusionChanged)
    {
        _targetHwnd = targetHwnd;
        _onOcclusionChanged = onOcclusionChanged;
        if (_targetHwnd != 0)
        {
            _winEventDelegate = OnWinEvent;
            _hookHandle = SetWinEventHook(
                EventSystemForeground,
                EventSystemForeground,
                0,
                _winEventDelegate,
                0,
                0,
                WinEventOutOfContext | WinEventSkipOwnProcess);
        }
    }

    /// <summary>主动检查一次当前前台窗口是否以全屏/无边框全屏遮挡目标窗口所在屏幕。</summary>
    public bool Refresh()
    {
        if (_disposed || _targetHwnd == 0)
        {
            return false;
        }

        var occluded = QueryCurrentOcclusion(_targetHwnd);
        if (occluded != IsOccluded)
        {
            IsOccluded = occluded;
            _onOcclusionChanged(occluded);
        }

        return occluded;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hookHandle != 0)
        {
            UnhookWinEvent(_hookHandle);
            _hookHandle = 0;
        }

        _winEventDelegate = null;
    }

    private void OnWinEvent(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (!_disposed)
        {
            Refresh();
        }
    }

    private static bool QueryCurrentOcclusion(nint targetHwnd)
    {
        var foregroundHwnd = GetForegroundWindow();
        if (foregroundHwnd == 0 || foregroundHwnd == targetHwnd)
        {
            return false;
        }

        var isVisible = IsWindowVisible(foregroundHwnd);
        var isMinimized = IsIconic(foregroundHwnd);
        var className = GetWindowClassName(foregroundHwnd);

        if (!GetWindowRect(foregroundHwnd, out var fgRaw))
        {
            return false;
        }

        var monitor = MonitorFromWindow(targetHwnd, MonitorDefaultToNearest);
        if (monitor == 0)
        {
            return false;
        }

        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
        {
            return false;
        }

        GetWindowRect(targetHwnd, out var targetRaw);

        return EvaluateOcclusion(
            targetHwnd,
            foregroundHwnd,
            isVisible,
            isMinimized,
            className,
            ToScreenRect(fgRaw),
            ToScreenRect(monitorInfo.Monitor),
            ToScreenRect(targetRaw));
    }

    public static bool IsIgnoredShellClass(string? className) =>
        !string.IsNullOrEmpty(className) && IgnoredShellClasses.Contains(className);

    public static bool IsFullscreenCovering(
        ScreenRect foregroundRect,
        ScreenRect targetMonitorRect,
        ScreenRect targetWindowRect,
        int tolerance = 2)
    {
        if (foregroundRect.IsEmpty || targetMonitorRect.IsEmpty)
        {
            return false;
        }

        var coversMonitor = foregroundRect.Left <= targetMonitorRect.Left + tolerance
            && foregroundRect.Top <= targetMonitorRect.Top + tolerance
            && foregroundRect.Right >= targetMonitorRect.Right - tolerance
            && foregroundRect.Bottom >= targetMonitorRect.Bottom - tolerance;

        if (!coversMonitor)
        {
            return false;
        }

        // 若目标窗口矩形有效且完全落在另一块显示器上（不在当前监视器范围内），则不算被该全屏窗口遮挡。
        if (!targetWindowRect.IsEmpty)
        {
            var intersectsTarget = foregroundRect.Left < targetWindowRect.Right
                && foregroundRect.Right > targetWindowRect.Left
                && foregroundRect.Top < targetWindowRect.Bottom
                && foregroundRect.Bottom > targetWindowRect.Top;
            if (!intersectsTarget)
            {
                return false;
            }
        }

        return true;
    }

    public static bool EvaluateOcclusion(
        nint targetHwnd,
        nint foregroundHwnd,
        bool isForegroundVisible,
        bool isForegroundMinimized,
        string? foregroundClassName,
        ScreenRect foregroundRect,
        ScreenRect targetMonitorRect,
        ScreenRect targetWindowRect)
    {
        if (targetHwnd == 0 || foregroundHwnd == 0 || foregroundHwnd == targetHwnd)
        {
            return false;
        }

        if (!isForegroundVisible || isForegroundMinimized)
        {
            return false;
        }

        if (IsIgnoredShellClass(foregroundClassName))
        {
            return false;
        }

        return IsFullscreenCovering(foregroundRect, targetMonitorRect, targetWindowRect);
    }

    private static ScreenRect ToScreenRect(NativeRect r) => new(r.Left, r.Top, r.Right, r.Bottom);

    private static unsafe string GetWindowClassName(nint hwnd)
    {
        char* buffer = stackalloc char[256];
        var length = GetClassNameW(hwnd, buffer, 256);
        return length > 0 ? new string(buffer, 0, length) : string.Empty;
    }

    private delegate void WinEventDelegate(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("User32.dll")]
    private static extern nint SetWinEventHook(
        uint eventMin,
        uint eventMax,
        nint hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [LibraryImport("User32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWinEvent(nint hWinEventHook);

    [LibraryImport("User32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("User32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint hwnd);

    [LibraryImport("User32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint hwnd);

    [LibraryImport("User32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hwnd, out NativeRect lpRect);

    [LibraryImport("User32.dll")]
    private static partial nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("User32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint hMonitor, ref MonitorInfo lpmi);

    [LibraryImport("User32.dll", EntryPoint = "GetClassNameW")]
    private static unsafe partial int GetClassNameW(nint hwnd, char* lpClassName, int nMaxCount);
}
