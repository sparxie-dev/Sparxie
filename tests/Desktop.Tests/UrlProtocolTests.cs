using Sparxie.Contracts.Models;
using Sparxie.Desktop.Services;
using Sparxie.Desktop.ViewModels;
using Sparxie.LauncherCore;

namespace Desktop.Tests;

public sealed class UrlProtocolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sparxie-url-protocol-" + Guid.NewGuid().ToString("N"));

    public UrlProtocolTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string ConfigPath => Path.Combine(_dir, "config.json");

    private sealed class FakeProtocolStore : IUrlProtocolStore
    {
        public Dictionary<(string Key, string Name), string> Values { get; } = new();
        public int WriteCount { get; private set; }
        public bool FailWrites { get; set; }

        public string? ReadString(string subKey, string valueName) =>
            Values.TryGetValue((subKey.ToLowerInvariant(), valueName.ToLowerInvariant()), out var value) ? value : null;

        public void WriteString(string subKey, string valueName, string value)
        {
            if (FailWrites)
            {
                throw new UnauthorizedAccessException("registry access denied");
            }

            WriteCount++;
            Values[(subKey.ToLowerInvariant(), valueName.ToLowerInvariant())] = value;
        }

        public void DeleteTree(string subKey)
        {
            var prefix = subKey.ToLowerInvariant();
            var toRemove = Values.Keys
                .Where(entry => entry.Key == prefix || entry.Key.StartsWith(prefix + "\\", StringComparison.Ordinal))
                .ToList();
            foreach (var key in toRemove)
            {
                Values.Remove(key);
            }
        }
    }

    // ---- 1. URI 解析与严格校验 ----

    [Theory]
    [InlineData("sparxie://open")]
    [InlineData("sparxie://open/")]
    [InlineData("SPARXIE://OPEN")]
    [InlineData("Sparxie://Open/")]
    public void Open链接解析成功(string raw)
    {
        Assert.True(UrlProtocol.TryParse(raw, out var command, out var error));
        Assert.Null(error);
        Assert.NotNull(command);
        Assert.Equal(UrlProtocolAction.Open, command.Action);
        Assert.Null(command.ProfileId);
    }

    [Theory]
    [InlineData("sparxie://launch/genshin", "genshin")]
    [InlineData("SPARXIE://LAUNCH/genshin-2", "genshin-2")]
    [InlineData("sparxie://launch/ext.acme.demo", "ext.acme.demo")]
    [InlineData("sparxie://launch/My_Profile.CN", "My_Profile.CN")]
    [InlineData("sparxie://launch/genshin%2D2", "genshin-2")]
    [InlineData("sparxie://launch/%E5%8E%9F%E7%A5%9E", "原神")]
    public void Launch链接解析并保留原始ProfileId大小写与UTF8解码(string raw, string expectedId)
    {
        Assert.True(UrlProtocol.TryParse(raw, out var command, out var error));
        Assert.Null(error);
        Assert.NotNull(command);
        Assert.Equal(UrlProtocolAction.Launch, command.Action);
        Assert.Equal(expectedId, command.ProfileId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://open")]
    [InlineData("https://launch/genshin")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("sparxie:open")]
    [InlineData("sparxie://")]
    [InlineData("sparxie://unknown")]
    [InlineData("sparxie://run/genshin")]
    [InlineData("sparxie://open/extra")]
    [InlineData("sparxie://open?foo=1")]
    [InlineData("sparxie://open#top")]
    [InlineData("sparxie://user@open")]
    [InlineData("sparxie://open:80")]
    [InlineData("sparxie://launch")]
    [InlineData("sparxie://launch/")]
    [InlineData("sparxie://launch/genshin/")]
    [InlineData("sparxie://launch/genshin/extra")]
    [InlineData("sparxie://launch/my profile")]
    [InlineData("sparxie://launch/my%20profile")]
    [InlineData("sparxie://launch/%09")]
    [InlineData("sparxie://launch/a/b")]
    [InlineData("sparxie://launch/a%2Fb")]
    [InlineData("sparxie://launch/a\\b")]
    [InlineData("sparxie://launch/a%5Cb")]
    [InlineData("sparxie://launch/.")]
    [InlineData("sparxie://launch/..")]
    [InlineData("sparxie://launch/a..b")]
    [InlineData("sparxie://launch/a/../genshin")]
    [InlineData("sparxie://launch/id%00evil")]
    [InlineData("sparxie://launch/id%0Aevil")]
    [InlineData("sparxie://launch/id%0Devil")]
    [InlineData("sparxie://launch/id\nevil")]
    [InlineData("sparxie://launch/id?arg=1")]
    [InlineData("sparxie://launch/id#frag")]
    [InlineData("sparxie://launch/id%22%20--flag")]
    [InlineData("sparxie://launch/id%252Ffoo")]
    [InlineData("sparxie://launch/bad%2")]
    [InlineData("sparxie://launch/bad%ZZ")]
    [InlineData("sparxie://launch/%FF")]
    public void 非法或注入型URI被优雅拒绝(string? raw)
    {
        Assert.False(UrlProtocol.TryParse(raw, out var command, out var error));
        Assert.Null(command);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void 超长URI和超长ProfileId被拒绝()
    {
        var tooLongId = "sparxie://launch/" + new string('a', UrlProtocol.MaxProfileIdLength + 1);
        Assert.False(UrlProtocol.TryParse(tooLongId, out _, out _));

        var tooLongUri = "sparxie://launch/" + new string('a', UrlProtocol.MaxUriLength);
        Assert.False(UrlProtocol.TryParse(tooLongUri, out _, out _));
    }

    [Fact]
    public void 命令行参数查找只提取sparxie协议参数()
    {
        Assert.Null(UrlProtocol.FindUriArgument(["--flag", @"C:\Games\foo.exe"]));
        Assert.Equal("sparxie://launch/genshin", UrlProtocol.FindUriArgument(["--other", "sparxie://launch/genshin"]));
        Assert.Equal("SPARXIE://unknown", UrlProtocol.FindUriArgument(["SPARXIE://unknown"]));
    }

    // ---- 2. HKCU 命令格式化、注册与便携目录迁移 ----

    [Fact]
    public void 含空格的可执行路径正确加引号格式化()
    {
        var exe = @"C:\Program Files\Sparxie Launcher\Sparxie.exe";

        Assert.Equal("\"C:\\Program Files\\Sparxie Launcher\\Sparxie.exe\" \"%1\"", UrlProtocolRegistrar.FormatCommand(exe));
        Assert.Equal("\"C:\\Program Files\\Sparxie Launcher\\Sparxie.exe\",0", UrlProtocolRegistrar.FormatDefaultIcon(exe));

        Assert.Throws<ArgumentException>(() => UrlProtocolRegistrar.FormatCommand(""));
        Assert.Throws<ArgumentException>(() => UrlProtocolRegistrar.FormatCommand("C:\\Bad\"Path\\Sparxie.exe"));
        Assert.Throws<ArgumentException>(() => UrlProtocolRegistrar.FormatCommand("C:\\Bad\nPath\\Sparxie.exe"));
    }

    [Fact]
    public void 便携布局优先选择根目录壳程序_否则回退当前进程路径()
    {
        var shellExe = Path.Combine(@"D:\Portable\Sparxie", "Sparxie.exe");
        var resolved = UrlProtocolRegistrar.ResolveExecutablePath(
            @"D:\Portable\Sparxie",
            @"D:\Portable\Sparxie\app-1.0.0\Sparxie.Desktop.exe",
            path => string.Equals(path, shellExe, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(shellExe, resolved);

        var devResolved = UrlProtocolRegistrar.ResolveExecutablePath(
            @"D:\Code\Sparxie\bin",
            @"D:\Code\Sparxie\bin\Sparxie.Desktop.exe",
            _ => false);
        Assert.Equal(@"D:\Code\Sparxie\bin\Sparxie.Desktop.exe", devResolved);
    }

    [Fact]
    public void 注册_注销与便携目录移动后自动刷新注册表()
    {
        var store = new FakeProtocolStore();
        var currentExe = @"D:\Tools\Sparxie\Sparxie.exe";
        var registrar = new UrlProtocolRegistrar(store, () => currentExe);

        // 未启用时不触碰注册表
        Assert.False(registrar.EnsureCurrentIfEnabled(enabled: false));
        Assert.Empty(store.Values);

        // 注册写入全部必要键值
        registrar.Register();
        Assert.True(registrar.IsRegisteredForCurrentExecutable());
        Assert.Equal(UrlProtocolRegistrar.ProtocolDescription, store.ReadString(UrlProtocolRegistrar.RootSubKey, string.Empty));
        Assert.Equal(string.Empty, store.ReadString(UrlProtocolRegistrar.RootSubKey, UrlProtocolRegistrar.UrlProtocolValueName));
        Assert.Equal("\"D:\\Tools\\Sparxie\\Sparxie.exe\" \"%1\"", registrar.GetRegisteredCommand());

        // 路径未变时启动检查不重复写注册表
        var writesBefore = store.WriteCount;
        Assert.False(registrar.EnsureCurrentIfEnabled(enabled: true));
        Assert.Equal(writesBefore, store.WriteCount);

        // 便携目录移动到含空格的新位置：启动时静默刷新
        currentExe = @"E:\My Games\Sparxie Portable\Sparxie.exe";
        Assert.False(registrar.IsRegisteredForCurrentExecutable());
        Assert.True(registrar.EnsureCurrentIfEnabled(enabled: true));
        Assert.True(registrar.IsRegisteredForCurrentExecutable());
        Assert.Equal("\"E:\\My Games\\Sparxie Portable\\Sparxie.exe\" \"%1\"", registrar.GetRegisteredCommand());

        // 注销清理整棵 sparxie 子树
        registrar.Unregister();
        Assert.Empty(store.Values);
        Assert.False(registrar.IsRegisteredForCurrentExecutable());
    }

    [Fact]
    public void 设置页开关默认关闭_切换同步HKCU与配置_失败时回退开关()
    {
        var store = new FakeProtocolStore();
        var registrar = new UrlProtocolRegistrar(store, () => @"D:\Apps\Sparxie\Sparxie.exe");
        var data = new DesktopDataService(ConfigPath);
        data.Load();
        var settings = new SettingsViewModel(data, urlProtocol: registrar);

        Assert.False(settings.EnableUrlProtocol);
        Assert.Empty(store.Values);

        settings.EnableUrlProtocol = true;
        Assert.True(settings.EnableUrlProtocol);
        Assert.True(data.Preferences.EnableUrlProtocol);
        Assert.True(registrar.IsRegisteredForCurrentExecutable());

        var reloaded = new DesktopDataService(ConfigPath);
        reloaded.Load();
        Assert.True(reloaded.Preferences.EnableUrlProtocol);

        settings.EnableUrlProtocol = false;
        Assert.False(settings.EnableUrlProtocol);
        Assert.False(data.Preferences.EnableUrlProtocol);
        Assert.Empty(store.Values);

        store.FailWrites = true;
        settings.EnableUrlProtocol = true;
        Assert.False(settings.EnableUrlProtocol);
        Assert.False(data.Preferences.EnableUrlProtocol);
        Assert.True(settings.HasUrlProtocolMessage);
    }

    // ---- 3. 外部协议路由、运行中保护与确认对话框 ----

    private (MainWindowViewModel Main, HomeViewModel Home, List<string> Launched, HashSet<GameKey> Running) CreateRoutingHarness()
    {
        var data = new DesktopDataService(ConfigPath);
        data.Load();
        data.AddProfile(new ProfileMutation(Id: "genshin-cn", DisplayName: "国服", Game: GameType.Genshin, ExecutablePath: @"D:\Games\Genshin\YuanShen.exe"));
        data.AddProfile(new ProfileMutation(Id: "sr-main", DisplayName: "星铁主号", Game: GameType.StarRail, ExecutablePath: @"D:\Games\StarRail\StarRail.exe"));

        var launched = new List<string>();
        var running = new HashSet<GameKey>();
        var home = new HomeViewModel(
            data,
            new LauncherService(),
            externalLaunchHandler: profile =>
            {
                launched.Add(profile.Id);
                return Task.CompletedTask;
            },
            runningDetector: game => running.Contains(game));

        var settingsPanel = new SettingsPanelState();
        var main = new MainWindowViewModel(
            home,
            new ProfileManagerViewModel(data),
            new SettingsViewModel(data, urlProtocol: new UrlProtocolRegistrar(new FakeProtocolStore(), () => @"D:\Sparxie.exe")),
            settingsPanel);

        return (main, home, launched, running);
    }

    [Fact]
    public async Task Open协议仅激活窗口_不打断当前页面也不触发启动()
    {
        var (main, _, launched, _) = CreateRoutingHarness();
        main.ShowProfilesCommand.Execute(null);
        main.ToggleSettingsCommand.Execute(null);

        var outcome = await main.HandleExternalUriAsync("sparxie://open");

        Assert.Equal(UrlProtocolOutcome.Opened, outcome);
        Assert.True(main.IsProfilesVisible);
        Assert.True(main.IsSettingsOpen);
        Assert.Empty(launched);
    }

    [Fact]
    public async Task Launch协议确认取消时选中目标配置但不启动()
    {
        var (main, home, launched, _) = CreateRoutingHarness();
        main.ShowProfilesCommand.Execute(null);
        main.ToggleSettingsCommand.Execute(null);

        HomeViewModel.ExternalLaunchPrompt? seenPrompt = null;
        home.ConfirmExternalLaunch = prompt =>
        {
            seenPrompt = prompt;
            return Task.FromResult(false);
        };

        var outcome = await main.HandleExternalUriAsync("sparxie://launch/sr-main");

        Assert.Equal(UrlProtocolOutcome.Cancelled, outcome);
        Assert.True(main.IsHomeVisible);
        Assert.False(main.IsSettingsOpen);
        Assert.Equal((GameKey)GameType.StarRail, home.SelectedGame);
        Assert.Equal("sr-main", home.SelectedProfile?.Id);
        Assert.NotNull(seenPrompt);
        Assert.Equal("sr-main", seenPrompt.ProfileId);
        Assert.Equal("星铁主号", seenPrompt.ProfileName);
        Assert.Equal("崩坏：星穹铁道", seenPrompt.GameName);
        Assert.Empty(launched);
    }

    [Fact]
    public async Task Launch协议确认接受后启动对应配置()
    {
        var (main, home, launched, _) = CreateRoutingHarness();
        home.ConfirmExternalLaunch = _ => Task.FromResult(true);

        var outcome = await main.HandleExternalUriAsync("sparxie://launch/sr-main");

        Assert.Equal(UrlProtocolOutcome.Launched, outcome);
        Assert.Equal(["sr-main"], launched);
        Assert.Equal("sr-main", home.SelectedProfile?.Id);
        Assert.Null(home.LaunchError);
    }

    [Fact]
    public async Task 未挂载确认回调时默认拒绝外部启动()
    {
        var (main, home, launched, _) = CreateRoutingHarness();
        home.ConfirmExternalLaunch = null;

        var outcome = await main.HandleExternalUriAsync("sparxie://launch/genshin-cn");

        Assert.Equal(UrlProtocolOutcome.Cancelled, outcome);
        Assert.Empty(launched);
    }

    [Fact]
    public async Task 游戏已在运行时外部链接不重复启动也不弹确认框()
    {
        var (main, home, launched, running) = CreateRoutingHarness();
        running.Add(GameType.StarRail);
        var prompted = false;
        home.ConfirmExternalLaunch = _ =>
        {
            prompted = true;
            return Task.FromResult(true);
        };

        var outcome = await main.HandleExternalUriAsync("sparxie://launch/sr-main");

        Assert.Equal(UrlProtocolOutcome.AlreadyRunning, outcome);
        Assert.False(prompted);
        Assert.Empty(launched);
    }

    [Fact]
    public async Task 未知配置ID或仅匹配显示名时给出可见错误且不启动()
    {
        var (main, home, launched, _) = CreateRoutingHarness();
        main.ToggleSettingsCommand.Execute(null);
        home.ConfirmExternalLaunch = _ => Task.FromResult(true);

        // "星铁主号" 是 DisplayName，不是 Id；严格按 ID 匹配时必须拒绝。
        var byNameOutcome = await main.HandleExternalUriAsync("sparxie://launch/%E6%98%9F%E9%93%81%E4%B8%BB%E5%8F%B7");
        Assert.Equal(UrlProtocolOutcome.UnknownProfile, byNameOutcome);
        Assert.False(main.IsSettingsOpen);
        Assert.True(home.HasLaunchError);
        Assert.Contains("不存在", home.LaunchError!.Title);
        Assert.Empty(launched);

        var malformedOutcome = await main.HandleExternalUriAsync("sparxie://launch/bad%2Fid");
        Assert.Equal(UrlProtocolOutcome.InvalidUri, malformedOutcome);
        Assert.True(home.HasLaunchError);
        Assert.Contains("无法识别", home.LaunchError!.Title);
        Assert.Empty(launched);
    }

    // ---- 4. 单实例热激活 URI 转发 ----

    [Fact]
    public void 单实例运行中再次启动时通过命名管道转发URI()
    {
        var instanceName = "SparxieTest-" + Guid.NewGuid().ToString("N");
        var received = new List<string?>();
        using var firstReady = new ManualResetEventSlim();
        using var secondReady = new ManualResetEventSlim();

        using var primary = SingleInstance.TryAcquire(
            uri =>
            {
                lock (received)
                {
                    received.Add(uri);
                    if (received.Count == 1)
                    {
                        firstReady.Set();
                    }
                    else if (received.Count == 2)
                    {
                        secondReady.Set();
                    }
                }
            },
            instanceName: instanceName);

        Assert.NotNull(primary);

        var secondaryWithUri = SingleInstance.TryAcquire(
            _ => { },
            activationUri: "sparxie://launch/genshin-cn",
            instanceName: instanceName);
        Assert.Null(secondaryWithUri);
        Assert.True(firstReady.Wait(TimeSpan.FromSeconds(5)));

        var secondaryPlain = SingleInstance.TryAcquire(
            _ => { },
            activationUri: null,
            instanceName: instanceName);
        Assert.Null(secondaryPlain);
        Assert.True(secondReady.Wait(TimeSpan.FromSeconds(5)));

        Assert.Equal(["sparxie://launch/genshin-cn", null], received);
    }

    [Fact]
    public void 单实例获取后立即释放不会抛异常且可重新获取()
    {
        var instanceName = "SparxieTest-" + Guid.NewGuid().ToString("N");
        for (var i = 0; i < 10; i++)
        {
            using var instance = SingleInstance.TryAcquire(_ => { }, instanceName: instanceName);
            Assert.NotNull(instance);
        }
    }
}
