using System.Diagnostics;
using System.Runtime.InteropServices;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Tools;
using FlaUI.UIA3;

namespace Desktop.E2E.Tests;

[CollectionDefinition("DesktopE2E", DisableParallelization = true)]
public sealed class DesktopE2ECollection : ICollectionFixture<DesktopAppFixture>;

/// <summary>
/// 通用桌面端 E2E 测试夹具：解析当前工作树编译产物路径、管理隔离临时目录、拉起/回收 Sparxie.Desktop.exe，并在失败时归档窗口截图与 desktop.log。
/// </summary>
public sealed class DesktopAppFixture : IDisposable
{
    private const string ArtifactsDirectoryEnvVar = "SPARXIE_E2E_ARTIFACTS_DIR";

    public string DesktopExePath { get; }

    public DesktopAppFixture()
    {
        DesktopExePath = ResolveDesktopExePath();
    }

    public DesktopAppSession StartSession(
        string testName,
        string? dataDir = null,
        string? instanceId = null,
        bool keepDataDirOnDispose = false,
        TimeSpan? readyTimeout = null)
    {
        var resolvedDataDir = dataDir ?? Path.Combine(
            Path.GetTempPath(),
            "sparxie-e2e",
            $"{SanitizeName(testName)}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(resolvedDataDir);

        var resolvedInstanceId = instanceId ?? $"e2e-{Guid.NewGuid():N}";
        return DesktopAppSession.Launch(
            DesktopExePath,
            testName,
            resolvedDataDir,
            resolvedInstanceId,
            keepDataDirOnDispose,
            readyTimeout ?? TimeSpan.FromSeconds(25));
    }

    public Process StartSecondaryProcess(string dataDir, string instanceId, string? extraArgs = null)
    {
        var args = $"--data-dir \"{dataDir}\" --instance-id \"{instanceId}\"";
        if (!string.IsNullOrWhiteSpace(extraArgs))
        {
            args += " " + extraArgs;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = DesktopExePath,
            Arguments = args,
            WorkingDirectory = Path.GetDirectoryName(DesktopExePath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
        };

        return Process.Start(startInfo)
            ?? throw new InvalidOperationException($"无法启动第二个 Sparxie.Desktop 进程：{DesktopExePath}");
    }

    public static string SaveFailureArtifacts(string testName, Window? mainWindow, string dataDir)
    {
        var artifactsRoot = ResolveArtifactsDirectory();
        Directory.CreateDirectory(artifactsRoot);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var folder = Path.Combine(artifactsRoot, $"{stamp}-{SanitizeName(testName)}");
        Directory.CreateDirectory(folder);

        try
        {
            if (mainWindow is not null)
            {
                using var capture = Capture.Element(mainWindow);
                capture.ToFile(Path.Combine(folder, "window.png"));
            }
            else
            {
                using var capture = Capture.Screen();
                capture.ToFile(Path.Combine(folder, "screen.png"));
            }
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(folder, "screenshot-error.txt"), ex.ToString());
        }

        var logSource = Path.Combine(dataDir, "logs", "desktop.log");
        if (File.Exists(logSource))
        {
            try
            {
                File.Copy(logSource, Path.Combine(folder, "desktop.log"), overwrite: true);
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(folder, "log-copy-error.txt"), ex.ToString());
            }
        }

        var configSource = Path.Combine(dataDir, "config.json");
        if (File.Exists(configSource))
        {
            try
            {
                File.Copy(configSource, Path.Combine(folder, "config.json"), overwrite: true);
            }
            catch
            {
                // 忽略辅助文件复制异常
            }
        }

        return folder;
    }

    private static string ResolveDesktopExePath()
    {
        var worktreeRoot = FindWorktreeRoot(AppContext.BaseDirectory);
        var desktopBin = Path.Combine(worktreeRoot, "src", "Sparxie.Desktop", "bin");
        if (Directory.Exists(desktopBin))
        {
            var candidates = Directory
                .EnumerateFiles(desktopBin, "Sparxie.Desktop.exe", SearchOption.AllDirectories)
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .ToList();

            if (candidates.Count > 0)
            {
                return candidates[0].FullName;
            }
        }

        throw new FileNotFoundException(
            $"未在工作树 {worktreeRoot} 中找到已编译的 Sparxie.Desktop.exe，请先执行 dotnet build src/Sparxie.Desktop/Sparxie.Desktop.csproj。");
    }

    private static string ResolveArtifactsDirectory()
    {
        var envOverride = Environment.GetEnvironmentVariable(ArtifactsDirectoryEnvVar);
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return Path.GetFullPath(envOverride.Trim().Trim('"'));
        }

        var worktreeRoot = TryFindWorktreeRoot(AppContext.BaseDirectory);
        if (worktreeRoot is not null)
        {
            var rootDir = new DirectoryInfo(worktreeRoot);
            if (rootDir.Parent is { Name: ".worktree" } worktreeContainer
                && worktreeContainer.Parent is { Name: ".pai" } paiDir)
            {
                return Path.Combine(paiDir.FullName, "temp", "e2e-artifacts");
            }

            return Path.Combine(worktreeRoot, ".pai", "temp", "e2e-artifacts");
        }

        return Path.Combine(Path.GetTempPath(), "sparxie-e2e-artifacts");
    }

    private static string FindWorktreeRoot(string startDir) =>
        TryFindWorktreeRoot(startDir)
        ?? throw new DirectoryNotFoundException($"从 {startDir} 向上未找到 Sparxie.slnx。");

    private static string? TryFindWorktreeRoot(string startDir)
    {
        var current = new DirectoryInfo(startDir);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Sparxie.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return null;
    }

    private static string SanitizeName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = raw.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '_' : c).ToArray();
        return new string(chars);
    }

    public void Dispose()
    {
    }
}

public sealed class DesktopAppSession : IDisposable
{
    private readonly bool _keepDataDirOnDispose;
    private bool _disposed;

    public string TestName { get; }
    public string DataDir { get; }
    public string InstanceId { get; }
    public Application App { get; }
    public UIA3Automation Automation { get; }
    public Window MainWindow { get; }
    public int ProcessId { get; }

    private DesktopAppSession(
        string testName,
        string dataDir,
        string instanceId,
        Application app,
        UIA3Automation automation,
        Window mainWindow,
        bool keepDataDirOnDispose)
    {
        TestName = testName;
        DataDir = dataDir;
        InstanceId = instanceId;
        App = app;
        Automation = automation;
        MainWindow = mainWindow;
        ProcessId = app.ProcessId;
        _keepDataDirOnDispose = keepDataDirOnDispose;
    }

    public static DesktopAppSession Launch(
        string exePath,
        string testName,
        string dataDir,
        string instanceId,
        bool keepDataDirOnDispose,
        TimeSpan readyTimeout)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = $"--data-dir \"{dataDir}\" --instance-id \"{instanceId}\"",
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
        };

        var app = Application.Launch(startInfo);
        var automation = new UIA3Automation();
        Window? mainWindow = null;

        try
        {
            var result = Retry.WhileNull(
                () =>
                {
                    if (app.HasExited)
                    {
                        return null;
                    }

                    try
                    {
                        var win = app.GetMainWindow(automation, TimeSpan.FromMilliseconds(500));
                        if (win is null)
                        {
                            return null;
                        }

                        var switcher = win.FindFirstDescendant(cf => cf.ByAutomationId("SwitcherButton"));
                        return switcher is not null ? win : null;
                    }
                    catch
                    {
                        return null;
                    }
                },
                readyTimeout,
                TimeSpan.FromMilliseconds(250));

            if (!result.Success || result.Result is null)
            {
                var artifactDir = DesktopAppFixture.SaveFailureArtifacts(testName, mainWindow, dataDir);
                throw new TimeoutException($"等待 Sparxie.Desktop 主窗口就绪超时（{readyTimeout.TotalSeconds:F0}s），已保存现场到：{artifactDir}");
            }

            mainWindow = result.Result;
            return new DesktopAppSession(testName, dataDir, instanceId, app, automation, mainWindow, keepDataDirOnDispose);
        }
        catch
        {
            try
            {
                if (!app.HasExited)
                {
                    app.Kill();
                    Retry.WhileFalse(() => app.HasExited, TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(100));
                }
            }
            catch
            {
            }

            automation.Dispose();
            app.Dispose();

            if (!keepDataDirOnDispose && Directory.Exists(dataDir))
            {
                try
                {
                    Directory.Delete(dataDir, recursive: true);
                }
                catch
                {
                    // 忽略临时目录清理占用
                }
            }

            throw;
        }
    }

    public void RunWithFailureArtifacts(Action action)
    {
        try
        {
            action();
        }
        catch
        {
            DesktopAppFixture.SaveFailureArtifacts(TestName, MainWindow, DataDir);
            throw;
        }
    }

    /// <summary>在主窗口以及同进程的顶层弹出窗口（MenuFlyout / ContentDialog）中查找元素。</summary>
    public AutomationElement? FindInProcess(Func<FlaUI.Core.Conditions.ConditionFactory, FlaUI.Core.Conditions.ConditionBase> conditionFunc)
    {
        var inMain = MainWindow.FindFirstDescendant(conditionFunc);
        if (inMain is not null)
        {
            return inMain;
        }

        var desktop = Automation.GetDesktop();
        foreach (var child in desktop.FindAllChildren(cf => cf.ByProcessId(ProcessId)))
        {
            var found = child.FindFirstDescendant(conditionFunc);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    public AutomationElement WaitForByAutomationId(string automationId, TimeSpan? timeout = null)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(10);
        var result = Retry.WhileNull(
            () => MainWindow.FindFirstDescendant(cf => cf.ByAutomationId(automationId)),
            wait,
            TimeSpan.FromMilliseconds(150),
            ignoreException: true);

        if (!result.Success || result.Result is null)
        {
            throw new TimeoutException($"在主窗口中未找到 AutomationId='{automationId}' 的控件（超时 {wait.TotalSeconds:F0}s）。");
        }

        return result.Result;
    }

    public IntPtr NativeWindowHandle => MainWindow.Properties.NativeWindowHandle.ValueOrDefault;

    public bool IsWindowMinimized => IsIconic(NativeWindowHandle);

    public bool IsForegroundWindow => GetForegroundWindow() == NativeWindowHandle;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (!App.HasExited)
            {
                App.Close();
                var exited = Retry.WhileFalse(() => App.HasExited, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100));
                if (!exited.Success && !App.HasExited)
                {
                    App.Kill();
                    Retry.WhileFalse(() => App.HasExited, TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(100));
                }
            }
        }
        catch
        {
            try
            {
                using var proc = Process.GetProcessById(ProcessId);
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
            }
            catch
            {
            }
        }
        finally
        {
            Automation.Dispose();
            App.Dispose();
        }

        if (!_keepDataDirOnDispose && Directory.Exists(DataDir))
        {
            try
            {
                Directory.Delete(DataDir, recursive: true);
            }
            catch
            {
                // 忽略临时目录清理占用
            }
        }
    }

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
}
