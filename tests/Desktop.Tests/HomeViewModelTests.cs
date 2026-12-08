using System.ComponentModel;
using System.Diagnostics;
using Sparxie.Contracts.Errors;
using Sparxie.Contracts.Models;
using Sparxie.Contracts.Rpc;
using Sparxie.Desktop.Services;
using Sparxie.Desktop.ViewModels;
using Sparxie.Infrastructure.Plugins;
using Sparxie.Infrastructure.Processes;
using Sparxie.LauncherCore;

namespace Desktop.Tests;

[Collection("GameDirectory")]
public sealed class HomeViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sparxie-home-vm-" + Guid.NewGuid().ToString("N"));
    private readonly Func<IReadOnlyList<GameDescriptor>> _originalPluginSource = GameDirectory.PluginSource;

    public HomeViewModelTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        GameDirectory.PluginSource = () => [];
        GameDirectory.Reload();
        GameDirectory.PluginSource = _originalPluginSource;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string ConfigPath => Path.Combine(_dir, "config.json");

    private GameBackgroundService OfflineBackgrounds() =>
        new(new HttpClient(new FailingHttpHandler()), Path.Combine(_dir, "bg-cache"));

    private DesktopDataService LoadData()
    {
        var data = new DesktopDataService(ConfigPath);
        data.Load();
        return data;
    }

    private static Task WaitUntilAsync(INotifyPropertyChanged source, Func<bool> condition, int timeoutMs = 5000)
    {
        if (condition())
        {
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (condition())
            {
                tcs.TrySetResult();
            }
        }

        source.PropertyChanged += OnChanged;
        if (condition())
        {
            source.PropertyChanged -= OnChanged;
            return Task.CompletedTask;
        }

        return WaitAndUnsubscribeAsync();

        async Task WaitAndUnsubscribeAsync()
        {
            try
            {
                await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
            }
            finally
            {
                source.PropertyChanged -= OnChanged;
            }
        }
    }

    [Fact]
    public void 切换游戏与配置持久化偏好_切回恢复记住的配置并迁移旧版键名()
    {
        var data = LoadData();
        data.AddProfile(new ProfileMutation(Id: "gs-cn", DisplayName: "国服", Game: GameType.Genshin, ExecutablePath: @"D:\G\YuanShen.exe"));
        data.AddProfile(new ProfileMutation(Id: "gs-os", DisplayName: "国际服", Game: GameType.Genshin, ExecutablePath: @"D:\G\GenshinImpact.exe"));
        data.AddProfile(new ProfileMutation(Id: "sr-1", DisplayName: "星铁主号", Game: GameType.StarRail, ExecutablePath: @"D:\S\StarRail.exe"));
        data.Preferences.LastProfileByGame["Genshin"] = "gs-cn"; // 旧版 PascalCase 键
        data.SavePreferences();

        var home = new HomeViewModel(data, new LauncherService(), OfflineBackgrounds());
        Assert.Equal((GameKey)GameType.Genshin, home.SelectedGame);
        Assert.True(home.HasMultipleProfiles);
        Assert.Equal("原神", home.SwitcherText);
        Assert.Equal("国服", home.SwitcherSubText);
        Assert.Equal("原神 · 国服", home.SwitcherLabel);

        // 切到国际服配置：更新 selectedProfileId、LastProfileByGame 并清掉旧 PascalCase 键
        var osItem = home.Profiles.Single(p => p.Profile.Id == "gs-os");
        home.SelectProfileCommand.Execute(osItem);
        Assert.Equal("gs-os", home.SelectedProfile?.Id);
        Assert.Equal("gs-os", data.Config.SelectedProfileId);
        Assert.False(data.Preferences.LastProfileByGame.ContainsKey("Genshin"));
        Assert.Equal("gs-os", data.Preferences.LastProfileByGame["genshin"]);

        // 切到星铁（单配置无副行），再切回原神应恢复国际服
        home.SelectGameCommand.Execute((GameKey)GameType.StarRail);
        Assert.Equal((GameKey)GameType.StarRail, home.SelectedGame);
        Assert.Equal("starRail", data.Preferences.SelectedGame);
        Assert.True(home.HasSingleProfile);
        Assert.Equal(string.Empty, home.SwitcherSubText);

        home.SelectGameCommand.Execute("genshin");
        Assert.Equal("gs-os", home.SelectedProfile?.Id);

        // 重新从磁盘加载，上次选中的游戏和配置都保留
        var reloaded = new HomeViewModel(LoadData(), new LauncherService(), OfflineBackgrounds());
        Assert.Equal((GameKey)GameType.Genshin, reloaded.SelectedGame);
        Assert.Equal("gs-os", reloaded.SelectedProfile?.Id);

        // 记住的配置被删掉后，切回游戏时回退到剩余首项
        data.RemoveProfile("gs-os");
        home.Refresh();
        home.SelectGameCommand.Execute((GameKey)GameType.StarRail);
        home.SelectGameCommand.Execute((GameKey)GameType.Genshin);
        Assert.Equal("gs-cn", home.SelectedProfile?.Id);
    }

    [Fact]
    public void 游戏路径缺失非法与存在时的状态与本地化文案()
    {
        var data = LoadData();
        var realExe = Path.Combine(_dir, "YuanShen.exe");
        File.WriteAllText(realExe, string.Empty);

        var pEmpty = data.AddProfile(new ProfileMutation(Id: "p-empty", DisplayName: "空路径", Game: GameType.Genshin, ExecutablePath: ""));
        var pMissing = data.AddProfile(new ProfileMutation(Id: "p-missing", DisplayName: "找不到", Game: GameType.Genshin, ExecutablePath: Path.Combine(_dir, "missing", "YuanShen.exe")));
        var pOk = data.AddProfile(new ProfileMutation(Id: "p-ok", DisplayName: "正常", Game: GameType.Genshin, ExecutablePath: realExe));

        var home = new HomeViewModel(data, new LauncherService(), OfflineBackgrounds());

        // 空路径
        home.SelectProfileCommand.Execute(home.Profiles.Single(p => p.Profile.Id == pEmpty.Id));
        Assert.Equal(ExecutablePathIssue.Empty, home.PathIssue);
        Assert.True(home.HasPathIssue);
        Assert.Equal("还没有设置 原神 的游戏路径", home.PathIssueMessage);

        // 找不到文件
        home.SelectProfileCommand.Execute(home.Profiles.Single(p => p.Profile.Id == pMissing.Id));
        Assert.Equal(ExecutablePathIssue.NotFound, home.PathIssue);
        Assert.True(home.HasPathIssue);
        Assert.Contains("找不到 原神", home.PathIssueMessage);

        // 相对路径与非白名单文件名（模拟外部手改配置后的本地化文案）
        pMissing.ExecutablePath = "YuanShen.exe";
        Assert.Equal(ExecutablePathIssue.NotFullyQualified, home.PathIssue);
        Assert.Contains("完整路径", home.PathIssueMessage);

        pMissing.ExecutablePath = @"D:\Games\Wrong.exe";
        Assert.Equal(ExecutablePathIssue.NotAllowed, home.PathIssue);
        Assert.Contains("不属于该游戏", home.PathIssueMessage);

        // 合法且存在的文件
        home.SelectProfileCommand.Execute(home.Profiles.Single(p => p.Profile.Id == pOk.Id));
        Assert.Equal(ExecutablePathIssue.None, home.PathIssue);
        Assert.False(home.HasPathIssue);
        Assert.Equal(string.Empty, home.PathIssueMessage);
        Assert.Equal(realExe, home.FirstExecutablePath(GameType.Genshin));
    }

    [Fact]
    public async Task 会话运行中_Steam等待取消与失败错误条状态切换正确()
    {
        var data = LoadData();
        var zzz = data.AddProfile(new ProfileMutation(Id: "zzz", DisplayName: "绝区零", Game: GameType.ZenlessZoneZero, ExecutablePath: @"D:\Z\ZenlessZoneZero.exe"));
        data.AddProfile(new ProfileMutation(Id: "sr", DisplayName: "星铁", Game: GameType.StarRail, ExecutablePath: @"D:\S\StarRail.exe"));
        data.Preferences.SelectedGame = GameIds.ZenlessZoneZero;
        data.SavePreferences();

        var cancelCalls = 0;
        LauncherSession? currentSession = null;
        var launcher = new LauncherService((profile, _) =>
        {
            currentSession = new LauncherSession(
                "sess-steam-1",
                profile,
                cancel: _ =>
                {
                    cancelCalls++;
                    return Task.FromResult(new CancelSessionResponse { Applied = true, Message = "ok" });
                });
            return Task.FromResult(currentSession);
        });

        var home = new HomeViewModel(data, launcher, OfflineBackgrounds());
        Assert.False(home.IsSelectedGameActive);
        Assert.Equal("启动游戏", home.LaunchLabel);
        Assert.True(home.LaunchCommand.CanExecute(null));

        // 1) 启动进入活动状态；切到星铁时星铁可启动，但 HasAnyActiveGame 仍为 true
        home.LaunchCommand.Execute(null);
        await WaitUntilAsync(home, () => home.IsSelectedGameActive);
        Assert.True(home.HasAnyActiveGame);
        Assert.Equal("运行中", home.LaunchLabel);
        Assert.False(home.LaunchCommand.CanExecute(null));

        home.SelectGameCommand.Execute((GameKey)GameType.StarRail);
        Assert.False(home.IsSelectedGameActive);
        Assert.True(home.HasAnyActiveGame);
        Assert.Equal("启动游戏", home.LaunchLabel);
        home.SelectGameCommand.Execute((GameKey)GameType.ZenlessZoneZero);

        // 2) WaitSteam 事件后按钮变为“取消启动”且允许点击
        currentSession!.Publish(new SessionEvent
        {
            SessionId = currentSession.SessionId,
            State = "Starting",
            Stage = (int)StageCode.WaitSteam,
            Message = "等待 Steam 确认",
        });
        await WaitUntilAsync(home, () => home.IsSelectedGameCancelable);
        Assert.Equal("取消启动", home.LaunchLabel);
        Assert.True(home.LaunchCommand.CanExecute(null));

        // 点击取消启动，随后收到 Failed 终态：不弹错误条
        home.LaunchCommand.Execute(null);
        await WaitUntilAsync(home, () => cancelCalls == 1 && !home.IsSelectedGameCancelable);
        currentSession.Publish(new SessionEvent { SessionId = currentSession.SessionId, State = "Failed", Message = "会话被取消" });
        await WaitUntilAsync(home, () => !home.IsSelectedGameActive);
        Assert.False(home.HasLaunchError);
        Assert.Equal("启动游戏", home.LaunchLabel);

        // 3) 非取消导致的 Failed 会弹出 LaunchError，且可被 DismissLaunchErrorCommand 关闭
        home.LaunchCommand.Execute(null);
        await WaitUntilAsync(home, () => home.IsSelectedGameActive);
        currentSession!.Publish(new SessionEvent { SessionId = currentSession.SessionId, State = "Failed", Message = "找不到文件 ZenlessZoneZero.exe" });
        await WaitUntilAsync(home, () => !home.IsSelectedGameActive && home.HasLaunchError);
        Assert.NotNull(home.LaunchError);
        Assert.Contains("绝区零", home.LaunchErrorDiagnostics);

        home.DismissLaunchErrorCommand.Execute(null);
        Assert.False(home.HasLaunchError);
        Assert.Equal(zzz.Id, home.SelectedProfile?.Id);
    }

    [Fact]
    public async Task 绝区零热切换布局状态_支持来回切换_失败保留原状态_禁用触屏或退出后隐藏()
    {
        var data = LoadData();
        data.AddProfile(new ProfileMutation(Id: "zzz-touch", DisplayName: "绝区零 触屏", Game: GameType.ZenlessZoneZero, ExecutablePath: @"D:\Z\ZenlessZoneZero.exe", DisableTouchUi: false));
        data.AddProfile(new ProfileMutation(Id: "zzz-pc", DisplayName: "绝区零 键鼠", Game: GameType.ZenlessZoneZero, ExecutablePath: @"D:\Z\ZenlessZoneZero.exe", DisableTouchUi: true));
        data.Preferences.SelectedGame = GameIds.ZenlessZoneZero;
        data.SavePreferences();

        var sentModes = new List<LayoutMode>();
        var nextApplied = true;
        LauncherSession? currentSession = null;
        var launcher = new LauncherService((profile, _) =>
        {
            currentSession = new LauncherSession(
                "sess-zzz-" + profile.Id,
                profile,
                setLayoutMode: (mode, _) =>
                {
                    sentModes.Add(mode);
                    return Task.FromResult(new SetLayoutModeResponse
                    {
                        Applied = nextApplied,
                        Message = nextApplied ? "ok" : "主窗口未就绪",
                    });
                });
            return Task.FromResult(currentSession);
        });

        var home = new HomeViewModel(data, launcher, OfflineBackgrounds());
        var gameRunningFired = 0;
        home.GameRunning += () => gameRunningFired++;

        Assert.False(home.HasRunningZzzTouchSession);
        Assert.False(home.ShowZzzLayoutToggle);
        Assert.False(home.CanToggleZzzLayoutMode);

        // 1) 触屏绝区零进入 Running：显示热切换，默认触屏态
        home.LaunchCommand.Execute(null);
        await WaitUntilAsync(home, () => home.IsSelectedGameActive);
        Assert.False(home.ShowZzzLayoutToggle); // Running 前不显示

        currentSession!.Publish(new SessionEvent { SessionId = currentSession.SessionId, State = "Running" });
        await WaitUntilAsync(home, () => home.HasRunningZzzTouchSession);
        Assert.Equal(1, gameRunningFired);
        Assert.True(home.ShowZzzLayoutToggle);
        Assert.True(home.CanToggleZzzLayoutMode);
        Assert.True(home.IsZzzTouchMode);
        Assert.Equal("切到 PC 键鼠", home.ZzzLayoutModeLabel);

        // 切到 PC 键鼠，再切回触屏
        home.ToggleZzzLayoutModeCommand.Execute(null);
        await WaitUntilAsync(home, () => !home.IsZzzTouchMode && home.CanToggleZzzLayoutMode);
        Assert.Equal("切到触屏", home.ZzzLayoutModeLabel);

        home.ToggleZzzLayoutModeCommand.Execute(null);
        await WaitUntilAsync(home, () => home.IsZzzTouchMode && home.CanToggleZzzLayoutMode);
        Assert.Equal([LayoutMode.Pc, LayoutMode.Touch], sentModes);

        // 下发失败时状态不翻转
        nextApplied = false;
        home.ToggleZzzLayoutModeCommand.Execute(null);
        await WaitUntilAsync(home, () => sentModes.Count == 3 && home.CanToggleZzzLayoutMode);
        Assert.True(home.IsZzzTouchMode);
        Assert.Contains("主窗口未就绪", home.StatusMessage);

        // 切到别的游戏时隐藏胶囊，切回绝区零重新显示
        home.SelectGameCommand.Execute((GameKey)GameType.Genshin);
        Assert.True(home.HasRunningZzzTouchSession);
        Assert.False(home.ShowZzzLayoutToggle);
        home.SelectGameCommand.Execute((GameKey)GameType.ZenlessZoneZero);
        Assert.True(home.ShowZzzLayoutToggle);

        // 会话结束：复位为隐藏且默认触屏态
        currentSession.Publish(new SessionEvent { SessionId = currentSession.SessionId, State = "Exited" });
        await WaitUntilAsync(home, () => !home.HasRunningZzzTouchSession && !home.IsSelectedGameActive);
        Assert.False(home.ShowZzzLayoutToggle);
        Assert.True(home.IsZzzTouchMode);

        // 2) DisableTouchUi=true 的绝区零进入 Running 不显示热切换胶囊
        home.SelectProfileCommand.Execute(home.Profiles.Single(p => p.Profile.Id == "zzz-pc"));
        home.LaunchCommand.Execute(null);
        await WaitUntilAsync(home, () => home.IsSelectedGameActive);
        currentSession!.Publish(new SessionEvent { SessionId = currentSession.SessionId, State = "Running" });
        await WaitUntilAsync(home, () => gameRunningFired == 2);
        Assert.False(home.HasRunningZzzTouchSession);
        Assert.False(home.ShowZzzLayoutToggle);

        currentSession.Publish(new SessionEvent { SessionId = currentSession.SessionId, State = "Exited" });
        await WaitUntilAsync(home, () => !home.IsSelectedGameActive);
    }

    [Fact]
    public async Task 外部运行中游戏检测_无调度队列安全跳过_有调度回调时发现并随进程退出恢复()
    {
        // 使用独立插件 EXE 名避免与并行 Broker.Tests 里的 StarRail.exe 冲突
        var uniqueExe = $"SparxieRunProbe{Guid.NewGuid():N}"[..24] + ".exe";
        const string pluginId = "ext.acme.runprobe";
        GameDirectory.PluginSource = () => [new GameDescriptor(pluginId, "进程探测游戏", [uniqueExe])];
        GameDirectory.Reload();

        var fakeExePath = Path.Combine(_dir, uniqueExe);
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), fakeExePath);

        var data = LoadData();
        data.AddProfile(new ProfileMutation(Id: "probe", DisplayName: "探测", GameId: pluginId, ExecutablePath: fakeExePath));
        data.Preferences.SelectedGame = pluginId;
        data.SavePreferences();

        // 无 UI 调度队列的普通测试线程：RefreshGameProcessAsync 安全跳过
        var headless = new HomeViewModel(data, new LauncherService(), OfflineBackgrounds());
        await headless.RefreshGameProcessAsync();
        Assert.False(headless.IsSelectedGameActive);

        using var runningGame = Process.Start(new ProcessStartInfo
        {
            FileName = fakeExePath,
            Arguments = "-t 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        Assert.NotNull(runningGame);

        try
        {
            var vm = new HomeViewModel(data, new LauncherService(), OfflineBackgrounds(), enqueue: action => action());
            await WaitUntilAsync(vm, () => vm.IsSelectedGameActive);
            Assert.True(vm.HasAnyActiveGame);
            Assert.Equal("运行中", vm.LaunchLabel);
            Assert.False(vm.LaunchCommand.CanExecute(null));

            // 切到其他游戏时放弃盯旧进程，切回再重新发现
            vm.SelectGameCommand.Execute((GameKey)GameType.Genshin);
            await WaitUntilAsync(vm, () => !vm.IsSelectedGameActive);
            vm.SelectGameCommand.Execute(pluginId);
            await WaitUntilAsync(vm, () => vm.IsSelectedGameActive);

            // 结束外部游戏进程：Exited 事件通过调度回调自动恢复为可启动
            runningGame.Kill(entireProcessTree: true);
            await runningGame.WaitForExitAsync();

            await WaitUntilAsync(vm, () => !vm.IsSelectedGameActive);
            Assert.Equal("启动游戏", vm.LaunchLabel);
            Assert.True(vm.LaunchCommand.CanExecute(null));
        }
        finally
        {
            if (!runningGame.HasExited)
            {
                runningGame.Kill(entireProcessTree: true);
                await runningGame.WaitForExitAsync();
            }
        }
    }

    private sealed class FailingHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("offline");
    }
}
