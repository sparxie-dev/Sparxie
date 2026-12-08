using System.Net;
using System.Text;
using Sparxie.Desktop.Services;
using Sparxie.Desktop.ViewModels;
using Sparxie.Infrastructure.Update;

namespace Desktop.Tests;

public sealed class SettingsViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sparxie-settings-vm-" + Guid.NewGuid().ToString("N"));

    public SettingsViewModelTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string ConfigPath => Path.Combine(_dir, "config.json");

    private DesktopDataService LoadData()
    {
        var data = new DesktopDataService(ConfigPath);
        data.Load();
        return data;
    }

    [Fact]
    public void 空白配置下默认偏好与派生枚举一致()
    {
        var vm = new SettingsViewModel(LoadData());

        Assert.Equal(0, vm.CloseBehaviorIndex);
        Assert.Equal(CloseBehavior.Ask, vm.CurrentCloseBehavior);
        Assert.Equal(0, vm.AfterLaunchIndex);
        Assert.Equal(AfterLaunchBehavior.Keep, vm.CurrentAfterLaunch);
        Assert.Equal(0, vm.ThemeIndex);
        Assert.False(vm.DebugMode);
        Assert.StartsWith("版本 ", vm.VersionText);
        Assert.False(vm.HasToolMessage);
        Assert.False(vm.HasUpdateStatus);
    }

    [Fact]
    public void 修改各偏好项立即自动保存并触发Saved_重开后完整保留()
    {
        var data = LoadData();
        var vm = new SettingsViewModel(data);
        var savedCount = 0;
        vm.Saved += () => savedCount++;

        vm.CloseBehaviorIndex = 1;
        vm.AfterLaunchIndex = 1;
        vm.ThemeIndex = 2;
        vm.DebugMode = true;

        Assert.Equal(4, savedCount);
        Assert.Equal(CloseBehavior.Tray, vm.CurrentCloseBehavior);
        Assert.Equal(AfterLaunchBehavior.Minimize, vm.CurrentAfterLaunch);

        var reloaded = new SettingsViewModel(LoadData());
        Assert.Equal(1, reloaded.CloseBehaviorIndex);
        Assert.Equal(CloseBehavior.Tray, reloaded.CurrentCloseBehavior);
        Assert.Equal(1, reloaded.AfterLaunchIndex);
        Assert.Equal(AfterLaunchBehavior.Minimize, reloaded.CurrentAfterLaunch);
        Assert.Equal(2, reloaded.ThemeIndex);
        Assert.True(reloaded.DebugMode);
    }

    [Fact]
    public void 越界序号与重复赋值被忽略_不修改配置也不触发Saved()
    {
        var data = LoadData();
        var vm = new SettingsViewModel(data);
        vm.CloseBehaviorIndex = 2;
        vm.AfterLaunchIndex = 1;
        vm.ThemeIndex = 1;

        var savedCount = 0;
        vm.Saved += () => savedCount++;

        // ComboBox 重建会回写 -1；越界值与相同值都应静默忽略
        vm.CloseBehaviorIndex = -1;
        vm.CloseBehaviorIndex = 3;
        vm.CloseBehaviorIndex = 2;
        vm.AfterLaunchIndex = -1;
        vm.AfterLaunchIndex = 2;
        vm.AfterLaunchIndex = 1;
        vm.ThemeIndex = -1;
        vm.ThemeIndex = 3;
        vm.ThemeIndex = 1;
        vm.UpdateChannelIndex = -1;
        vm.UpdateChannelIndex = 2;
        vm.UpdateSourceIndex = -1;
        vm.UpdateSourceIndex = 4;

        Assert.Equal(0, savedCount);
        Assert.Equal(2, vm.CloseBehaviorIndex);
        Assert.Equal(1, vm.AfterLaunchIndex);
        Assert.Equal(1, vm.ThemeIndex);
        Assert.Equal(0, vm.UpdateChannelIndex);
        Assert.Equal(0, vm.UpdateSourceIndex);
    }

    [Fact]
    public async Task 手动检查更新_发现新版本触发UpdateFound_无新版本或断网只更新状态文案()
    {
        var data = LoadData();
        UpdateCheckResult? found = null;

        // 1) 新版本可用
        var newer = CreateVmWithUpdateResponses(data, version: "99.0.0", failNetwork: false);
        newer.UpdateFound += result => found = result;
        await ExecuteCheckUpdateAsync(newer);

        Assert.NotNull(found);
        Assert.Equal("99.0.0", found!.Manifest.Version);
        Assert.Contains("99.0.0", newer.UpdateStatusText);
        Assert.False(newer.IsCheckingUpdate);

        // 2) 已是最新版本（0.0.1 不大于任何构建版本）
        UpdateCheckResult? noneFound = null;
        var latest = CreateVmWithUpdateResponses(data, version: "0.0.1", failNetwork: false);
        latest.UpdateFound += result => noneFound = result;
        await ExecuteCheckUpdateAsync(latest);

        Assert.Null(noneFound);
        Assert.Contains("已是最新版本", latest.UpdateStatusText);
        Assert.False(latest.IsCheckingUpdate);

        // 3) 所有更新源均不可达
        var offline = CreateVmWithUpdateResponses(data, version: "99.0.0", failNetwork: true);
        await ExecuteCheckUpdateAsync(offline);

        Assert.Contains("检查更新失败", offline.UpdateStatusText);
        Assert.False(offline.IsCheckingUpdate);
    }

    private static SettingsViewModel CreateVmWithUpdateResponses(DesktopDataService data, string version, bool failNetwork)
    {
        var handler = new StubHttpHandler(req =>
        {
            if (failNetwork)
            {
                throw new HttpRequestException("offline");
            }

            var path = req.RequestUri!.AbsolutePath;
            var json = path.EndsWith("mirrors.json", StringComparison.OrdinalIgnoreCase)
                ? """{ "mirrors": [] }"""
                : path.EndsWith("changelog.json", StringComparison.OrdinalIgnoreCase)
                    ? $$"""{ "releases": [ { "version": "{{version}}", "channel": "stable", "notes": "- test" } ] }"""
                    : $$"""
                      {
                        "version": "{{version}}",
                        "channel": "stable",
                        "releasePage": "https://example.com/release",
                        "fullPackage": { "fileName": "app.zip", "url": "https://example.com/app.zip", "size": 100, "sha256": "abc" }
                      }
                      """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });
        var client = new MultiSourceUpdateClient(
            new HttpClient(handler),
            new Dictionary<UpdateSourcePreference, string>
            {
                [UpdateSourcePreference.Website] = "https://updates.example.com/",
                [UpdateSourcePreference.JsDelivr] = "https://cdn.example.com/",
                [UpdateSourcePreference.GitHub] = "https://raw.example.com/",
            },
            perSourceTimeout: TimeSpan.FromSeconds(2));
        return new SettingsViewModel(data, new UpdateCoordinator(data, client: client));
    }

    private static async Task ExecuteCheckUpdateAsync(SettingsViewModel vm)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.IsCheckingUpdate) && !vm.IsCheckingUpdate)
            {
                done.TrySetResult();
            }
        };

        vm.CheckUpdateCommand.Execute(null);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
