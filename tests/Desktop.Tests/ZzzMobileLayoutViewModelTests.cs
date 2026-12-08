using System.Text.Json.Nodes;
using Sparxie.Contracts.Errors;
using Sparxie.Contracts.Models;
using Sparxie.Contracts.Rpc;
using Sparxie.Desktop.Services;
using Sparxie.Desktop.ViewModels;
using Sparxie.Infrastructure.Zzz;
using Sparxie.LauncherCore;

namespace Desktop.Tests;

public sealed class ZzzMobileLayoutViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sparxie-zzz-vm-tests", Guid.NewGuid().ToString("N"));

    public ZzzMobileLayoutViewModelTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // 测试临时目录清理失败不影响结果
        }
    }

    private ProfileManagerViewModel CreateZzzManager()
    {
        var data = new DesktopDataService(Path.Combine(_dir, "config.json"));
        data.Load();
        var manager = new ProfileManagerViewModel(data);
        manager.SetScope(GameType.ZenlessZoneZero);
        return manager;
    }

    [Fact]
    public void 未设置路径时显示提示且禁用导出覆盖()
    {
        var manager = CreateZzzManager();

        Assert.True(manager.SelectedProfile!.IsZzz);
        Assert.False(manager.HasZzzAccounts);
        Assert.False(manager.CanManageZzzLayout);
        Assert.True(manager.HasZzzLayoutHint);
    }

    [Fact]
    public void 设置绝区零路径后自动发现账号并支持跨UID导出与覆盖()
    {
        var gameDir = Path.Combine(_dir, "ZenlessZoneZero Game");
        var exePath = Path.Combine(gameDir, "ZenlessZoneZero.exe");
        var localStorage = Path.Combine(gameDir, "ZenlessZoneZero_Data", "Persistent", "LocalStorage");
        Directory.CreateDirectory(localStorage);
        File.WriteAllText(exePath, string.Empty);

        var usdA = Path.Combine(localStorage, "USD_10001.bin");
        var usdB = Path.Combine(localStorage, "USD_20002.bin");
        SleepyCodec.WriteString(usdA, new JsonObject
        {
            ["MobileButtonSceneLayouts"] = "layout-from-A",
            ["configMobileButtons"] = new JsonObject { ["size"] = 1.1 },
            ["privateA"] = "stay-in-A",
        }.ToJsonString());
        SleepyCodec.WriteString(usdB, new JsonObject
        {
            ["MobileButtonSceneLayouts"] = "layout-old-B",
            ["privateB"] = "stay-in-B",
        }.ToJsonString());

        var manager = CreateZzzManager();
        manager.SelectedProfile!.ExecutablePath = exePath;

        Assert.Equal(2, manager.ZzzAccounts.Count);
        Assert.True(manager.HasZzzAccounts);
        Assert.True(manager.CanManageZzzLayout);
        Assert.False(manager.HasZzzLayoutHint);

        // 选中 UID 10001 导出
        manager.SelectedZzzAccount = manager.ZzzAccounts.Single(a => a.Uid == "10001");
        var exportFile = Path.Combine(_dir, "exported.json");
        Assert.True(manager.ExportSelectedZzzLayout(exportFile));
        Assert.Contains("10001", manager.StatusMessage);

        // 切到 UID 20002 并导入覆盖
        manager.SelectedZzzAccount = manager.ZzzAccounts.Single(a => a.Uid == "20002");
        var package = manager.PreviewImportZzzLayout(exportFile);
        Assert.NotNull(package);
        Assert.Equal("10001", package.SourceUid);
        Assert.True(manager.ApplyImportedZzzLayout(package));
        Assert.Contains("20002", manager.StatusMessage);

        var mergedB = JsonNode.Parse(SleepyCodec.ReadString(usdB))!.AsObject();
        Assert.Equal("layout-from-A", mergedB["MobileButtonSceneLayouts"]!.GetValue<string>());
        Assert.Equal(1.1, mergedB["configMobileButtons"]!["size"]!.GetValue<double>());
        Assert.Equal("stay-in-B", mergedB["privateB"]!.GetValue<string>());
        Assert.False(mergedB.ContainsKey("privateA"));
    }

    private string CreateZzzInstall(string folderName)
    {
        var gameDir = Path.Combine(_dir, folderName);
        var exePath = Path.Combine(gameDir, "ZenlessZoneZero.exe");
        Directory.CreateDirectory(Path.Combine(gameDir, "ZenlessZoneZero_Data", "Persistent", "LocalStorage"));
        File.WriteAllText(exePath, string.Empty);
        return exePath;
    }

    private static string WriteUsd(string exePath, string uid, JsonObject content, DateTime? writeTimeUtc = null)
    {
        var dir = ZzzMobileLayoutService.ResolveLocalStorageDirectory(exePath)!;
        var path = Path.Combine(dir, $"USD_{uid}.bin");
        SleepyCodec.WriteString(path, content.ToJsonString());
        if (writeTimeUtc is { } utc)
        {
            File.SetLastWriteTimeUtc(path, utc);
        }

        return path;
    }

    private static JsonObject ReadUsd(string usdPath) =>
        JsonNode.Parse(SleepyCodec.ReadString(usdPath))!.AsObject();

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("等待异步状态变更超时");
            }

            await Task.Delay(15);
        }
    }

    [Fact]
    public async Task 主页绝区零启动前自动应用预设与退出后跨配置同步_含热切换仍正常捕获()
    {
        var data = new DesktopDataService(Path.Combine(_dir, "config.json"));
        data.Load();
        data.Preferences.AutoSyncZzzMobileLayout = true;
        data.Preferences.SelectedGame = GameIds.ZenlessZoneZero;

        var cnExe = CreateZzzInstall("ZZZ_CN");
        var osExe = CreateZzzInstall("ZZZ_OS");
        var cnUsd = WriteUsd(cnExe, "1001", new JsonObject
        {
            ["MobileButtonSceneLayouts"] = "cn-old",
            ["privateCn"] = "stay",
        }, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
        var osUsd = WriteUsd(osExe, "2002", new JsonObject
        {
            ["MobileButtonSceneLayouts"] = "os-old",
            ["privateOs"] = "stay",
        }, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));

        var cnProfile = data.AddProfile(new ProfileMutation(Id: "zzz-cn", DisplayName: "国服", Game: GameType.ZenlessZoneZero, ExecutablePath: cnExe));
        var osProfile = data.AddProfile(new ProfileMutation(Id: "zzz-os", DisplayName: "国际服", Game: GameType.ZenlessZoneZero, ExecutablePath: osExe));
        data.SelectProfile(cnProfile.Id);

        var library = new ZzzMobileLayoutLibrary(Path.Combine(_dir, "zzz-layouts"));
        LauncherSession? currentSession = null;
        var layoutModeCalls = 0;

        var launcher = new LauncherService((profile, _) =>
        {
            currentSession = new LauncherSession(
                "sess-zzz-1",
                profile,
                setLayoutMode: (_, _) =>
                {
                    layoutModeCalls++;
                    return Task.FromResult(new SetLayoutModeResponse { Applied = true });
                });
            return Task.FromResult(currentSession);
        });

        var home = new HomeViewModel(
            data,
            launcher,
            zzzLayoutLibrary: library,
            primaryDisplaySizeProvider: () => (2560, 1600));

        // 1) 启动国服 -> 运行中热切换到 PC 模式 -> 修改布局并正常退出 -> 仍捕获到 2560×1600 预设库
        home.LaunchCommand.Execute(null);
        await WaitUntilAsync(() => currentSession is not null);

        currentSession!.Publish(new SessionEvent { SessionId = "sess-zzz-1", State = "Running", Stage = (int)StageCode.Running });
        await WaitUntilAsync(() => home.HasRunningZzzTouchSession);

        home.ToggleZzzLayoutModeCommand.Execute(null);
        await WaitUntilAsync(() => layoutModeCalls == 1 && !home.IsZzzTouchMode);

        WriteUsd(cnExe, "1001", new JsonObject
        {
            ["MobileButtonSceneLayouts"] = "cn-2560x1600-edited",
            ["privateCn"] = "stay",
        }, new DateTime(2026, 12, 1, 10, 30, 0, DateTimeKind.Utc));

        currentSession.Publish(new SessionEvent { SessionId = "sess-zzz-1", State = "Exited", Stage = (int)StageCode.Wait });
        await WaitUntilAsync(() => !home.IsSelectedGameActive);

        var saved = library.FindBestMatch(2560, 1600).Preset;
        Assert.NotNull(saved);
        Assert.Equal("cn-2560x1600-edited", saved!.Package.Layout["MobileButtonSceneLayouts"]!.GetValue<string>());

        // 2) 切到国际服并在同分辨率启动 -> 启动前自动把 2560×1600 预设写入国际服账号且保留私有数据
        home.SelectProfileCommand.Execute(home.Profiles.Single(p => p.Profile.Id == osProfile.Id));
        currentSession = null;
        home.LaunchCommand.Execute(null);
        await WaitUntilAsync(() => currentSession is not null);

        var mergedOs = ReadUsd(osUsd);
        Assert.Equal("cn-2560x1600-edited", mergedOs["MobileButtonSceneLayouts"]!.GetValue<string>());
        Assert.Equal("stay", mergedOs["privateOs"]!.GetValue<string>());

        currentSession!.Publish(new SessionEvent { SessionId = "sess-zzz-1", State = "Exited", Stage = (int)StageCode.Wait });
        await WaitUntilAsync(() => !home.IsSelectedGameActive);
    }

    [Fact]
    public async Task 失败会话与禁用触屏时不应用也不捕获_且IO异常不阻塞启动()
    {
        var data = new DesktopDataService(Path.Combine(_dir, "config.json"));
        data.Load();
        data.Preferences.AutoSyncZzzMobileLayout = true;
        data.Preferences.SelectedGame = GameIds.ZenlessZoneZero;

        var exe = CreateZzzInstall("ZZZ_Edge");
        var usd = WriteUsd(exe, "3001", new JsonObject { ["MobileButtonSceneLayouts"] = "original" }, new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));

        var library = new ZzzMobileLayoutLibrary(Path.Combine(_dir, "zzz-layouts"));
        var seedExe = CreateZzzInstall("ZZZ_Seed");
        var seedUsd = WriteUsd(seedExe, "999", new JsonObject { ["MobileButtonSceneLayouts"] = "from-library" });
        library.SaveFromAccountFile(seedUsd, 1920, 1080);

        // 1) DisableTouchUi == true：跳过启动前应用与退出后捕获
        var pcProfile = data.AddProfile(new ProfileMutation(
            Id: "zzz-pc",
            DisplayName: "纯键鼠",
            Game: GameType.ZenlessZoneZero,
            ExecutablePath: exe,
            DisableTouchUi: true));
        data.SelectProfile(pcProfile.Id);

        LauncherSession? currentSession = null;
        var startCount = 0;
        var launcher = new LauncherService((profile, _) =>
        {
            startCount++;
            currentSession = new LauncherSession($"sess-{startCount}", profile);
            return Task.FromResult(currentSession);
        });

        var home = new HomeViewModel(data, launcher, zzzLayoutLibrary: library, primaryDisplaySizeProvider: () => (1920, 1080));
        home.LaunchCommand.Execute(null);
        await WaitUntilAsync(() => currentSession is not null);
        Assert.Equal("original", ReadUsd(usd)["MobileButtonSceneLayouts"]!.GetValue<string>());

        WriteUsd(exe, "3001", new JsonObject { ["MobileButtonSceneLayouts"] = "pc-ignored" }, new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc));
        currentSession!.Publish(new SessionEvent { SessionId = "sess-1", State = "Exited", Stage = (int)StageCode.Wait });
        await WaitUntilAsync(() => !home.IsSelectedGameActive);
        Assert.Equal("from-library", library.FindBestMatch(1920, 1080).Preset!.Package.Layout["MobileButtonSceneLayouts"]!.GetValue<string>());

        // 2) Failed 终态不触发捕获
        var touchProfile = data.AddProfile(new ProfileMutation(Id: "zzz-touch", DisplayName: "触屏", Game: GameType.ZenlessZoneZero, ExecutablePath: exe));
        home.Refresh();
        home.SelectProfileCommand.Execute(home.Profiles.Single(p => p.Profile.Id == touchProfile.Id));
        currentSession = null;
        home.LaunchCommand.Execute(null);
        await WaitUntilAsync(() => currentSession is not null);
        Assert.Equal("from-library", ReadUsd(usd)["MobileButtonSceneLayouts"]!.GetValue<string>());

        WriteUsd(exe, "3001", new JsonObject { ["MobileButtonSceneLayouts"] = "should-not-capture-on-fail" }, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
        currentSession!.Publish(new SessionEvent { SessionId = "sess-2", State = "Failed", Stage = (int)StageCode.HostFault, Message = "boom" });
        await WaitUntilAsync(() => !home.IsSelectedGameActive);
        Assert.Equal("from-library", library.FindBestMatch(1920, 1080).Preset!.Package.Layout["MobileButtonSceneLayouts"]!.GetValue<string>());

        // 3) 独占锁定 USD 文件制造 IOException：不阻塞游戏正常拉起
        currentSession = null;
        using (var lockStream = new FileStream(usd, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            home.LaunchCommand.Execute(null);
            await WaitUntilAsync(() => currentSession is not null);
            Assert.Equal(3, startCount);
        }

        currentSession!.Publish(new SessionEvent { SessionId = "sess-3", State = "Exited", Stage = (int)StageCode.Wait });
        await WaitUntilAsync(() => !home.IsSelectedGameActive);
    }

    [Fact]
    public void 设置抽屉与绝区零配置页双向同步开关并支持预设库保存应用导出删除()
    {
        var data = new DesktopDataService(Path.Combine(_dir, "config.json"));
        data.Load();
        var exe = CreateZzzInstall("ZZZ_UI");
        var usdA = WriteUsd(exe, "5001", new JsonObject { ["MobileButtonSceneLayouts"] = "from-5001", ["keepA"] = 1 });
        var usdB = WriteUsd(exe, "5002", new JsonObject { ["MobileButtonSceneLayouts"] = "from-5002", ["keepB"] = 2 });

        var library = new ZzzMobileLayoutLibrary(Path.Combine(_dir, "zzz-layouts"));
        var home = new HomeViewModel(data, new LauncherService(), zzzLayoutLibrary: library);
        var profiles = new ProfileManagerViewModel(data, zzzLayoutLibrary: library, primaryDisplaySizeProvider: () => (2560, 1600));
        var settings = new SettingsViewModel(data);
        _ = new MainWindowViewModel(home, profiles, settings, new SettingsPanelState());

        profiles.SetScope(GameType.ZenlessZoneZero);
        profiles.SelectedProfile!.ExecutablePath = exe;

        // 默认关闭，两端双向同步且持久化
        Assert.False(settings.AutoSyncZzzMobileLayout);
        Assert.False(profiles.AutoSyncZzzMobileLayout);

        settings.AutoSyncZzzMobileLayout = true;
        Assert.True(profiles.AutoSyncZzzMobileLayout);
        Assert.True(data.Preferences.AutoSyncZzzMobileLayout);

        var reloaded = new DesktopDataService(data.ConfigPath);
        reloaded.Load();
        Assert.True(reloaded.Preferences.AutoSyncZzzMobileLayout);

        profiles.AutoSyncZzzMobileLayout = false;
        Assert.False(settings.AutoSyncZzzMobileLayout);
        Assert.False(data.Preferences.AutoSyncZzzMobileLayout);

        // 保存失败时回滚内存值并保持两端一致
        using (new FileStream(data.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            profiles.AutoSyncZzzMobileLayout = true;
            Assert.False(profiles.AutoSyncZzzMobileLayout);
            Assert.False(settings.AutoSyncZzzMobileLayout);
            Assert.False(data.Preferences.AutoSyncZzzMobileLayout);
            Assert.Contains("保存自动切换设置失败", profiles.StatusMessage);
        }

        // 实时目标分辨率提示（当前无预设）
        Assert.Contains("2560×1600", profiles.ZzzTargetResolutionSummary);
        Assert.Contains("16:10", profiles.ZzzTargetResolutionSummary);
        Assert.Contains("暂无匹配预设", profiles.ZzzTargetResolutionSummary);

        // 保存 UID 5001 到跨配置布局库 -> 列表更新 & 精确匹配提示生效
        profiles.SelectedZzzAccount = profiles.ZzzAccounts.Single(a => a.Uid == "5001");
        Assert.True(profiles.SaveSelectedZzzAccountToLibrary());
        Assert.Single(profiles.ZzzLayoutPresets);
        Assert.Contains("精确匹配", profiles.ZzzTargetResolutionSummary);

        // 切分辨率覆盖到 1920×1200（同 16:10 比例）-> 实时显示按比例匹配
        profiles.SelectedProfile.OverrideResolution = true;
        profiles.SelectedProfile.CustomResolution = true;
        profiles.SelectedProfile.CustomWidth = 1920;
        profiles.SelectedProfile.CustomHeight = 1200;
        Assert.Contains("1920×1200", profiles.ZzzTargetResolutionSummary);
        Assert.Contains("按比例匹配 2560×1600", profiles.ZzzTargetResolutionSummary);

        // 应用该预设到 UID 5002 并导出再删除
        profiles.SelectedZzzAccount = profiles.ZzzAccounts.Single(a => a.Uid == "5002");
        var preset = profiles.ZzzLayoutPresets.Single().Preset;
        Assert.True(profiles.ApplyZzzPresetToSelectedAccount(preset));
        Assert.Equal("from-5001", ReadUsd(usdB)["MobileButtonSceneLayouts"]!.GetValue<string>());
        Assert.Equal(2, ReadUsd(usdB)["keepB"]!.GetValue<int>());

        var exportedPath = Path.Combine(_dir, "exported-preset.json");
        Assert.True(profiles.ExportZzzPreset(preset, exportedPath));
        Assert.True(File.Exists(exportedPath));

        Assert.True(profiles.DeleteZzzPreset(preset));
        Assert.Empty(profiles.ZzzLayoutPresets);
        Assert.Contains("暂无匹配预设", profiles.ZzzTargetResolutionSummary);
    }
}
