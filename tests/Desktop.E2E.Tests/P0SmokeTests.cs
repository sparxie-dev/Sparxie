using System.Runtime.InteropServices;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FlaUI.Core.WindowsAPI;

namespace Desktop.E2E.Tests;

[Collection("DesktopE2E")]
[Trait("Category", "E2E")]
public sealed class P0SmokeTests(DesktopAppFixture fixture)
{
    private const int SwMinimize = 6;
    private const int SwRestore = 9;

    [Fact]
    public void ColdStart_HomeKeyElementsReady()
    {
        using var session = fixture.StartSession(nameof(ColdStart_HomeKeyElementsReady));
        session.RunWithFailureArtifacts(() =>
        {
            var switcher = session.WaitForByAutomationId("SwitcherButton");
            var gameSettings = session.WaitForByAutomationId("GameSettingsButton");
            var launch = session.WaitForByAutomationId("LaunchButton");
            var settingsToggle = session.WaitForByAutomationId("SettingsToggleButton");

            Assert.True(switcher.IsEnabled, "游戏切换按钮应处于可用状态");
            Assert.True(gameSettings.IsEnabled, "游戏设置按钮应处于可用状态");
            Assert.False(launch.IsOffscreen, "启动按钮应处于可见渲染状态");
            Assert.True(settingsToggle.IsEnabled, "应用设置按钮应处于可用状态");
            Assert.False(session.App.HasExited, "主进程不应异常退出");
            AssertNoUnhandledException(session.DataDir);
        });
    }

    [Fact]
    public void ProfileManager_CreateEditDelete_PersistsAcrossRestart()
    {
        const string customProfileName = "E2E测试配置";
        var dataDir = Path.Combine(
            Path.GetTempPath(),
            "sparxie-e2e",
            $"{nameof(ProfileManager_CreateEditDelete_PersistsAcrossRestart)}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);

        try
        {
            // 1. 首次启动：新建并重命名配置
            using (var session1 = fixture.StartSession(
                       nameof(ProfileManager_CreateEditDelete_PersistsAcrossRestart) + "_Create",
                       dataDir: dataDir,
                       keepDataDirOnDispose: true))
            {
                session1.RunWithFailureArtifacts(() =>
                {
                    session1.WaitForByAutomationId("GameSettingsButton").AsButton().Invoke();
                    var addButton = session1.WaitForByAutomationId("AddProfileButton").AsButton();
                    addButton.Invoke();

                    var nameBox = session1.WaitForByAutomationId("ProfileNameTextBox").AsTextBox();
                    nameBox.Focus();
                    nameBox.Text = customProfileName;
                    Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(200));
                    // 把焦点移到游戏 EXE 输入框，确保 WinUI TextBox 失焦提交
                    session1.WaitForByAutomationId("ProfileExecutableTextBox").Focus();

                    var persisted = Retry.WhileFalse(
                        () => HasProfileDisplayName(dataDir, customProfileName),
                        TimeSpan.FromSeconds(8),
                        TimeSpan.FromMilliseconds(150));
                    Assert.True(persisted.Success, "新建并编辑的配置名称应持久化到 config.json");
                    AssertNoUnhandledException(dataDir);
                });
            }

            // 2. 重启应用：验证配置已持久化，然后删除该配置
            using (var session2 = fixture.StartSession(
                       nameof(ProfileManager_CreateEditDelete_PersistsAcrossRestart) + "_Delete",
                       dataDir: dataDir,
                       keepDataDirOnDispose: true))
            {
                session2.RunWithFailureArtifacts(() =>
                {
                    session2.WaitForByAutomationId("GameSettingsButton").AsButton().Invoke();
                    var tabs = session2.WaitForByAutomationId("ProfileTabs");
                    var targetTab = Retry.WhileNull(
                        () => tabs.FindFirstDescendant(cf => cf.ByName(customProfileName)),
                        TimeSpan.FromSeconds(8),
                        TimeSpan.FromMilliseconds(150));
                    Assert.True(targetTab.Success && targetTab.Result is not null, "重启后配置列表中应仍存在新建的配置");

                    // 选中新建的配置（通过 ListViewItem 的 SelectionItemPattern 确保切换成功），再删除
                    var tabItem = targetTab.Result!;
                    var selectable = tabItem.Patterns.SelectionItem.IsSupported ? tabItem : tabItem.Parent;
                    if (selectable is not null && selectable.Patterns.SelectionItem.IsSupported)
                    {
                        selectable.Patterns.SelectionItem.Pattern.Select();
                    }
                    else
                    {
                        tabItem.Click();
                    }

                    var selectedSwitched = Retry.WhileFalse(
                        () => string.Equals(
                            session2.WaitForByAutomationId("ProfileNameTextBox").AsTextBox().Text,
                            customProfileName,
                            StringComparison.Ordinal),
                        TimeSpan.FromSeconds(5),
                        TimeSpan.FromMilliseconds(100),
                        ignoreException: true);
                    Assert.True(selectedSwitched.Success, "应已切换到新建的配置后再执行删除");

                    session2.MainWindow.SetForeground();
                    Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(150));
                    var moreButton = session2.WaitForByAutomationId("MoreProfileActionsButton").AsButton();
                    moreButton.Focus();
                    moreButton.Invoke();
                    var deleteMenuItem = Retry.WhileNull(
                        () => session2.FindInProcess(cf => cf.ByAutomationId("DeleteMenuItem"))
                              ?? session2.FindInProcess(cf => cf.ByName("删除当前配置")),
                        TimeSpan.FromSeconds(3),
                        TimeSpan.FromMilliseconds(100),
                        ignoreException: true);
                    if (!deleteMenuItem.Success || deleteMenuItem.Result is null)
                    {
                        session2.MainWindow.SetForeground();
                        moreButton.Click();
                        deleteMenuItem = Retry.WhileNull(
                            () => session2.FindInProcess(cf => cf.ByAutomationId("DeleteMenuItem"))
                                  ?? session2.FindInProcess(cf => cf.ByName("删除当前配置")),
                            TimeSpan.FromSeconds(5),
                            TimeSpan.FromMilliseconds(100),
                            ignoreException: true);
                    }
                    Assert.True(deleteMenuItem.Success && deleteMenuItem.Result is not null, "应出现删除当前配置菜单项");
                    if (deleteMenuItem.Result!.Patterns.Invoke.IsSupported)
                    {
                        deleteMenuItem.Result.Patterns.Invoke.Pattern.Invoke();
                    }
                    else
                    {
                        deleteMenuItem.Result.Click();
                    }

                    var confirmDeleteButton = Retry.WhileNull(
                        () => session2.FindInProcess(cf => cf.ByName("删除")),
                        TimeSpan.FromSeconds(5),
                        TimeSpan.FromMilliseconds(100),
                        ignoreException: true);
                    Assert.True(confirmDeleteButton.Success && confirmDeleteButton.Result is not null, "应弹出删除确认对话框");
                    confirmDeleteButton.Result!.AsButton().Invoke();

                    var deleted = Retry.WhileTrue(
                        () => HasProfileDisplayName(dataDir, customProfileName),
                        TimeSpan.FromSeconds(8),
                        TimeSpan.FromMilliseconds(150));
                    Assert.True(deleted.Success, "删除配置后 config.json 不应再包含该配置");
                    AssertNoUnhandledException(dataDir);
                });
            }

            // 3. 再次重启：确认删除状态持久化
            using (var session3 = fixture.StartSession(
                       nameof(ProfileManager_CreateEditDelete_PersistsAcrossRestart) + "_VerifyDeleted",
                       dataDir: dataDir,
                       keepDataDirOnDispose: true))
            {
                session3.RunWithFailureArtifacts(() =>
                {
                    session3.WaitForByAutomationId("GameSettingsButton").AsButton().Invoke();
                    session3.WaitForByAutomationId("AddProfileButton");
                    Assert.False(HasProfileDisplayName(dataDir, customProfileName), "再次重启后已删除的配置不应重新出现");
                    AssertNoUnhandledException(dataDir);
                });
            }
        }
        finally
        {
            if (Directory.Exists(dataDir))
            {
                try
                {
                    Directory.Delete(dataDir, recursive: true);
                }
                catch
                {
                }
            }
        }
    }

    [Fact]
    public void Window_MinimizeAndRestore_Succeeds()
    {
        using var session = fixture.StartSession(nameof(Window_MinimizeAndRestore_Succeeds));
        session.RunWithFailureArtifacts(() =>
        {
            var hwnd = session.NativeWindowHandle;
            Assert.NotEqual(IntPtr.Zero, hwnd);

            ShowWindow(hwnd, SwMinimize);
            var minimized = Retry.WhileFalse(() => session.IsWindowMinimized, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100));
            Assert.True(minimized.Success, "主窗口应成功最小化");

            ShowWindow(hwnd, SwRestore);
            var restored = Retry.WhileTrue(() => session.IsWindowMinimized, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100));
            Assert.True(restored.Success, "主窗口应成功从最小化恢复");

            var switcher = session.WaitForByAutomationId("SwitcherButton");
            var launch = session.WaitForByAutomationId("LaunchButton");
            Assert.True(switcher.IsEnabled, "窗口恢复后游戏切换按钮应保持可用");
            Assert.False(launch.IsOffscreen, "窗口恢复后启动按钮应保持可见");
            AssertNoUnhandledException(session.DataDir);
        });
    }

    [Fact]
    public void SingleInstance_SecondLaunch_ExitsQuicklyAndActivatesExistingWindow()
    {
        var instanceId = $"e2e-single-{Guid.NewGuid():N}";
        using var session = fixture.StartSession(
            nameof(SingleInstance_SecondLaunch_ExitsQuicklyAndActivatesExistingWindow),
            instanceId: instanceId);

        session.RunWithFailureArtifacts(() =>
        {
            var hwnd = session.NativeWindowHandle;
            Assert.NotEqual(IntPtr.Zero, hwnd);

            // 先把原实例窗口最小化，便于验证二次拉起后是否被唤醒恢复
            ShowWindow(hwnd, SwMinimize);
            var minimized = Retry.WhileFalse(() => session.IsWindowMinimized, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100));
            Assert.True(minimized.Success, "前置条件：原实例窗口应已最小化");

            using var second = fixture.StartSecondaryProcess(session.DataDir, instanceId);
            var exited = second.WaitForExit(10_000);
            if (!exited)
            {
                try
                {
                    second.Kill(entireProcessTree: true);
                }
                catch
                {
                }
            }

            Assert.True(exited, "使用相同 --instance-id 的第二个进程应在 10 秒内快速退出");
            Assert.Equal(0, second.ExitCode);

            var restored = Retry.WhileTrue(() => session.IsWindowMinimized, TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(150));
            Assert.True(restored.Success, "二次拉起后原实例窗口应被唤醒恢复");
            Assert.False(session.App.HasExited, "原实例进程应继续运行");
            AssertNoUnhandledException(session.DataDir);
        });
    }

    private static bool HasProfileDisplayName(string dataDir, string displayName)
    {
        var path = Path.Combine(dataDir, "config.json");
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("profiles", out var profiles) || profiles.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var profile in profiles.EnumerateArray())
            {
                if (profile.TryGetProperty("displayName", out var nameElement)
                    && string.Equals(nameElement.GetString(), displayName, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void AssertNoUnhandledException(string dataDir)
    {
        var logPath = Path.Combine(dataDir, "logs", "desktop.log");
        if (!File.Exists(logPath))
        {
            return;
        }

        using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        var content = reader.ReadToEnd();
        Assert.DoesNotContain("未捕获异常", content, StringComparison.Ordinal);
        Assert.DoesNotContain("进程级未处理异常", content, StringComparison.Ordinal);
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
