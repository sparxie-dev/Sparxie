using System.ComponentModel;
using System.Threading.Channels;
using Sparxie.Contracts.Errors;
using Sparxie.Contracts.Models;
using Sparxie.Contracts.Rpc;
using Sparxie.Desktop.Services;
using Sparxie.Desktop.ViewModels;
using Sparxie.Infrastructure.Playtime;
using Sparxie.LauncherCore;

namespace Desktop.Tests;

public sealed class PlaytimeViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sparxie-playtime-ui-" + Guid.NewGuid().ToString("N"));

    public PlaytimeViewModelTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // 测试清理失败不影响结论
        }
    }

    private string ConfigPath => Path.Combine(_dir, "config.json");
    private string PlaytimePath => Path.Combine(_dir, "playtime.json");

    private (DesktopDataService Data, GameProfile GenshinCn, GameProfile GenshinGlobal) CreateData()
    {
        var data = new DesktopDataService(ConfigPath);
        data.Load();
        var cn = data.AddProfile(new ProfileMutation(
            Id: "genshin-cn",
            DisplayName: "国服",
            Game: GameType.Genshin,
            ExecutablePath: @"D:\Games\Genshin\YuanShen.exe"));
        var global = data.AddProfile(new ProfileMutation(
            Id: "genshin-global",
            DisplayName: "国际服",
            Game: GameType.Genshin,
            ExecutablePath: @"D:\Games\Genshin\GenshinImpact.exe"));
        data.SelectProfile(cn.Id);
        return (data, cn, global);
    }

    [Fact]
    public void 零时长隐藏_有记录时主页与配置页同步展示格式化时长()
    {
        var (data, cn, global) = CreateData();
        var store = new PlaytimeStore(PlaytimePath);
        var home = new HomeViewModel(data, new LauncherService(), store, openUri: _ => { });
        var profiles = new ProfileManagerViewModel(data, playtimeStore: store);
        profiles.SetScope(GameType.Genshin);

        // 0 秒时隐藏，不留视觉噪音
        Assert.False(home.HasCurrentProfilePlaytime);
        Assert.Equal(string.Empty, home.CurrentProfilePlaytime);
        Assert.False(profiles.SelectedProfile!.HasPlaytime);
        Assert.Equal(string.Empty, profiles.SelectedProfile.PlaytimeSummary);

        // 写入后两处 ViewModel 立即更新
        store.AddSeconds(cn.Id, 2700, DateTimeOffset.UtcNow);
        Assert.True(home.HasCurrentProfilePlaytime);
        Assert.Equal("45 分钟", home.CurrentProfilePlaytime);
        Assert.Equal("已游玩 45 分钟", home.CurrentProfilePlaytimeTooltip);
        Assert.True(profiles.SelectedProfile.HasPlaytime);
        Assert.Equal("45 分钟", profiles.SelectedProfile.PlaytimeText);
        Assert.Equal("已游玩 45 分钟", profiles.SelectedProfile.PlaytimeSummary);

        // 切到另一配置（12.5 小时）
        store.AddSeconds(global.Id, 45000, DateTimeOffset.UtcNow);
        var globalItem = home.Profiles.Single(p => p.Profile.Id == global.Id);
        home.SelectProfileCommand.Execute(globalItem);
        Assert.Equal("12.5 小时", home.CurrentProfilePlaytime);
    }

    [Fact]
    public async Task 会话Running到Exited期间心跳与退场增量准确落盘并刷新UI()
    {
        var (data, cn, _) = CreateData();
        var store = new PlaytimeStore(PlaytimePath);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 20, 0, 0, TimeSpan.Zero));
        var openedUris = new List<Uri>();

        var home = new HomeViewModel(data, new LauncherService(), store, clock, openUri: openedUris.Add);
        var profiles = new ProfileManagerViewModel(data, playtimeStore: store);
        profiles.SetScope(GameType.Genshin);

        var channel = Channel.CreateUnbounded<SessionEvent>();
        var observeTask = home.ObserveSessionEventsAsync(cn, "sess-1", channel.Reader.ReadAllAsync());

        // Starting 阶段不开始计时
        await channel.Writer.WriteAsync(new SessionEvent { SessionId = "sess-1", State = "Starting", Stage = (int)StageCode.CreateProcess });
        clock.Advance(TimeSpan.FromSeconds(120));
        Assert.Equal(0, store.Get(cn.Id).TotalSeconds);

        // 进入 Running 后启动 60 秒心跳（Starward 默认关闭，不唤起协议）
        await channel.Writer.WriteAsync(new SessionEvent { SessionId = "sess-1", State = "Running", Stage = (int)StageCode.Running, GamePid = 4242 });
        await WaitUntilAsync(() => home.IsSelectedGameActive && home.StatusMessage.Contains("Running"));
        Assert.Empty(openedUris);

        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(60, store.Get(cn.Id).TotalSeconds);
        Assert.Equal("1 分钟", home.CurrentProfilePlaytime);
        Assert.Equal("已游玩 1 分钟", profiles.SelectedProfile!.PlaytimeSummary);

        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(120, store.Get(cn.Id).TotalSeconds);

        // 正常退出：仅补交最后 35 秒
        clock.Advance(TimeSpan.FromSeconds(35));
        await channel.Writer.WriteAsync(new SessionEvent { SessionId = "sess-1", State = "Exited", Stage = (int)StageCode.Wait, Message = "游戏已退出，运行 00:02:35" });
        channel.Writer.Complete();
        await observeTask;

        Assert.Equal(155, store.Get(cn.Id).TotalSeconds);
        Assert.False(home.IsSelectedGameActive);
        Assert.Equal("2 分钟", home.CurrentProfilePlaytime);
    }

    [Fact]
    public async Task 启动阶段失败不计入时长也不触发Starward联动()
    {
        var (data, cn, _) = CreateData();
        data.Preferences.EnableStarwardPlaytime = true;
        var store = new PlaytimeStore(PlaytimePath);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 21, 0, 0, TimeSpan.Zero));
        var openedUris = new List<Uri>();

        var home = new HomeViewModel(data, new LauncherService(), store, clock, openUri: openedUris.Add);
        var channel = Channel.CreateUnbounded<SessionEvent>();
        var observeTask = home.ObserveSessionEventsAsync(cn, "sess-fail", channel.Reader.ReadAllAsync());

        await channel.Writer.WriteAsync(new SessionEvent { SessionId = "sess-fail", State = "Starting", Stage = (int)StageCode.CreateProcess });
        clock.Advance(TimeSpan.FromSeconds(90));
        await channel.Writer.WriteAsync(new SessionEvent { SessionId = "sess-fail", State = "Failed", Stage = (int)StageCode.Validation, Message = "失败" });
        channel.Writer.Complete();
        await observeTask;

        Assert.Equal(0, store.Get(cn.Id).TotalSeconds);
        Assert.Empty(openedUris);
    }

    [Fact]
    public async Task 窗口退出刷盘后会话结束不重复累计()
    {
        var (data, cn, _) = CreateData();
        var store = new PlaytimeStore(PlaytimePath);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 22, 0, 0, TimeSpan.Zero));

        var home = new HomeViewModel(data, new LauncherService(), store, clock, openUri: _ => { });
        var channel = Channel.CreateUnbounded<SessionEvent>();
        var observeTask = home.ObserveSessionEventsAsync(cn, "sess-close", channel.Reader.ReadAllAsync());

        await channel.Writer.WriteAsync(new SessionEvent { SessionId = "sess-close", State = "Running", Stage = (int)StageCode.Running, GamePid = 1001 });
        await WaitUntilAsync(() => home.StatusMessage.Contains("Running"));

        clock.Advance(TimeSpan.FromSeconds(80)); // 60s 心跳 + 20s 尾数
        home.FlushActivePlaytime();
        Assert.Equal(80, store.Get(cn.Id).TotalSeconds);

        // 即使事件流稍后结束也不再重复提交
        clock.Advance(TimeSpan.FromSeconds(40));
        await channel.Writer.WriteAsync(new SessionEvent { SessionId = "sess-close", State = "Exited", Stage = (int)StageCode.Wait });
        channel.Writer.Complete();
        await observeTask;

        Assert.Equal(80, store.Get(cn.Id).TotalSeconds);
    }

    [Fact]
    public async Task Starward联动开关持久化_开启时唤起协议且缺失Starward不中断会话()
    {
        var (data, cn, _) = CreateData();
        var settings = new SettingsViewModel(data);
        Assert.False(settings.EnableStarwardPlaytime);

        settings.EnableStarwardPlaytime = true;
        var reloaded = new DesktopDataService(ConfigPath);
        reloaded.Load();
        Assert.True(new SettingsViewModel(reloaded).EnableStarwardPlaytime);

        // 正常触发 starward://playtime/hk4e_cn?pid=5678
        var opened = new List<Uri>();
        var store = new PlaytimeStore(PlaytimePath);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 23, 0, 0, TimeSpan.Zero));
        var home = new HomeViewModel(reloaded, new LauncherService(), store, clock, openUri: opened.Add);

        var ch1 = Channel.CreateUnbounded<SessionEvent>();
        var task1 = home.ObserveSessionEventsAsync(cn, "s1", ch1.Reader.ReadAllAsync());
        await ch1.Writer.WriteAsync(new SessionEvent { SessionId = "s1", State = "Running", Stage = (int)StageCode.Running, GamePid = 5678 });
        await ch1.Writer.WriteAsync(new SessionEvent { SessionId = "s1", State = "Exited", Stage = (int)StageCode.Wait });
        ch1.Writer.Complete();
        await task1;

        var uri = Assert.Single(opened);
        Assert.Equal("starward://playtime/hk4e_cn?pid=5678", uri.AbsoluteUri);

        // 协议唤起失败（未安装 Starward）时会话仍正常计时并完成，不报启动错误
        var failingHome = new HomeViewModel(reloaded, new LauncherService(), store, clock, openUri: _ => throw new Win32Exception("not installed"));
        var ch2 = Channel.CreateUnbounded<SessionEvent>();
        var task2 = failingHome.ObserveSessionEventsAsync(cn, "s2", ch2.Reader.ReadAllAsync());
        await ch2.Writer.WriteAsync(new SessionEvent { SessionId = "s2", State = "Running", Stage = (int)StageCode.Running, GamePid = 5678 });
        await WaitUntilAsync(() => failingHome.StatusMessage.Contains("Running"));
        clock.Advance(TimeSpan.FromSeconds(60));
        await ch2.Writer.WriteAsync(new SessionEvent { SessionId = "s2", State = "Exited", Stage = (int)StageCode.Wait });
        ch2.Writer.Complete();
        await task2;

        Assert.Null(failingHome.LaunchError);
        Assert.Equal(60, store.Get(cn.Id).TotalSeconds);
    }

    [Fact]
    public async Task 第三方插件或缺少PID时跳过Starward联动但仍记录Sparxie自有计时()
    {
        var (data, cn, _) = CreateData();
        data.Preferences.EnableStarwardPlaytime = true;
        var plugin = new GameProfile
        {
            Id = "plugin-endfield",
            DisplayName = "终末地",
            Game = "ext.demo.endfield",
            ExecutablePath = @"D:\Games\Endfield\Endfield.exe",
        };

        var store = new PlaytimeStore(PlaytimePath);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 2, 10, 0, 0, TimeSpan.Zero));
        var opened = new List<Uri>();
        var home = new HomeViewModel(data, new LauncherService(), store, clock, openUri: opened.Add);

        // 1) 第三方插件（即使 pid > 0）：跳过 Starward，自有计时照常记录
        var pluginCh = Channel.CreateUnbounded<SessionEvent>();
        var pluginTask = home.ObserveSessionEventsAsync(plugin, "s-plugin", pluginCh.Reader.ReadAllAsync());
        await pluginCh.Writer.WriteAsync(new SessionEvent { SessionId = "s-plugin", State = "Running", Stage = (int)StageCode.Running, GamePid = 7777 });
        await WaitUntilAsync(() => home.StatusMessage.Contains("Running"));
        clock.Advance(TimeSpan.FromSeconds(60));
        await pluginCh.Writer.WriteAsync(new SessionEvent { SessionId = "s-plugin", State = "Exited", Stage = (int)StageCode.Wait });
        pluginCh.Writer.Complete();
        await pluginTask;

        Assert.Empty(opened);
        Assert.Equal(60, store.Get(plugin.Id).TotalSeconds);

        // 2) 内置游戏但 pid == 0：跳过 Starward，自有计时照常记录
        var noPidCh = Channel.CreateUnbounded<SessionEvent>();
        var noPidTask = home.ObserveSessionEventsAsync(cn, "s-nopid", noPidCh.Reader.ReadAllAsync());
        await noPidCh.Writer.WriteAsync(new SessionEvent { SessionId = "s-nopid", State = "Running", Stage = (int)StageCode.Running, GamePid = 0 });
        await WaitUntilAsync(() => home.StatusMessage.Contains("Running"));
        clock.Advance(TimeSpan.FromSeconds(60));
        await noPidCh.Writer.WriteAsync(new SessionEvent { SessionId = "s-nopid", State = "Exited", Stage = (int)StageCode.Wait });
        noPidCh.Writer.Complete();
        await noPidTask;

        Assert.Empty(opened);
        Assert.Equal(60, store.Get(cn.Id).TotalSeconds);
    }

    [Fact]
    public void 配置页收到实时时长更新时不触发配置自动保存()
    {
        var (data, cn, _) = CreateData();
        var store = new PlaytimeStore(PlaytimePath);
        var profiles = new ProfileManagerViewModel(data, playtimeStore: store);
        profiles.SetScope(GameType.Genshin);
        var beforeConfig = File.ReadAllText(ConfigPath);

        // 即使当前正在编辑一个不合法路径，实时时长更新也不应触发 SaveEditor 报错
        store.AddSeconds(cn.Id, 1800, DateTimeOffset.UtcNow);

        Assert.False(profiles.HasStatus);
        Assert.Equal("已游玩 30 分钟", profiles.SelectedProfile!.PlaytimeSummary);
        Assert.Equal(beforeConfig, File.ReadAllText(ConfigPath));
    }

    [Fact]
    public void 同步到Starward总时长时主页与配置页区分展示触屏与总计()
    {
        var (data, cn, global) = CreateData();
        var store = new PlaytimeStore(PlaytimePath);
        store.AddSeconds(cn.Id, 2700, DateTimeOffset.UtcNow); // 45 分钟触屏时间

        var fakeStarward = new FakeStarwardPlaytimeReader(new Dictionary<string, long>
        {
            ["hk4e_cn"] = 36000, // 10 小时总时间
        });

        var home = new HomeViewModel(data, new LauncherService(), store, starwardPlaytimeReader: fakeStarward);
        Assert.True(home.HasCurrentProfilePlaytime);
        Assert.Equal("触屏 45 分钟 · 总计 10 小时", home.CurrentProfilePlaytime);
        Assert.Equal("触屏时间 45 分钟 · 总时间 10 小时（Starward）", home.CurrentProfilePlaytimeTooltip);

        var profiles = new ProfileManagerViewModel(data, playtimeStore: store, starwardPlaytimeReader: fakeStarward);
        profiles.SetScope(GameType.Genshin);
        Assert.Equal("触屏 45 分钟 · 总计 10 小时", profiles.SelectedProfile!.PlaytimeSummary);

        // 切换到无 Starward 记录且触屏时长为 0 的配置时，不显示 0 小时占位
        home.SelectProfileCommand.Execute(home.Profiles.First(p => p.Profile.Id == global.Id));
        Assert.False(home.HasCurrentProfilePlaytime);
        Assert.Equal(string.Empty, home.CurrentProfilePlaytime);
    }

    [Fact]
    public void 仅存在Starward总时长且无触屏记录时展示总计并在无Starward时回退()
    {
        var (data, cn, _) = CreateData();
        var store = new PlaytimeStore(PlaytimePath);
        var fakeStarward = new FakeStarwardPlaytimeReader(new Dictionary<string, long>
        {
            ["hk4e_cn"] = 7200, // 2 小时
        });

        var home = new HomeViewModel(data, new LauncherService(), store, starwardPlaytimeReader: fakeStarward);
        Assert.True(home.HasCurrentProfilePlaytime);
        Assert.Equal("总计 2 小时", home.CurrentProfilePlaytime);
        Assert.Equal("总时间 2 小时（Starward）", home.CurrentProfilePlaytimeTooltip);

        // 未安装 Starward（reader 为 null）且有触屏记录时，保持原简洁单口径
        store.AddSeconds(cn.Id, 1800, DateTimeOffset.UtcNow);
        var homeNoStarward = new HomeViewModel(data, new LauncherService(), store);
        Assert.Equal("30 分钟", homeNoStarward.CurrentProfilePlaytime);
        Assert.Equal("已游玩 30 分钟", homeNoStarward.CurrentProfilePlaytimeTooltip);
    }

    private sealed class FakeStarwardPlaytimeReader(Dictionary<string, long> totals) : IStarwardPlaytimeReader
    {
        public int InvalidateCount { get; private set; }

        public long? TryGetTotalSeconds(string? gameId, string? executablePath, Sparxie.Infrastructure.Processes.IGameRegistry? registry = null)
        {
            var biz = StarwardPlaytimeBridge.ResolveGameBiz(gameId, executablePath, registry);
            return TryGetTotalSecondsByGameBiz(biz);
        }

        public long? TryGetTotalSecondsByGameBiz(string? gameBiz)
            => gameBiz is not null && totals.TryGetValue(gameBiz, out var s) && s > 0 ? s : null;

        public void InvalidateCache() => InvalidateCount++;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    private sealed class FakeTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc;
        private readonly List<FakeTimer> _timers = [];

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta)
        {
            var target = _utcNow + delta;
            while (true)
            {
                var next = _timers
                    .Where(t => !t.Disposed && t.NextDueUtc <= target)
                    .OrderBy(t => t.NextDueUtc)
                    .FirstOrDefault();
                if (next is null)
                {
                    break;
                }

                _utcNow = next.NextDueUtc;
                next.Fire();
            }

            _utcNow = target;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(callback, state, _utcNow + dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        private sealed class FakeTimer(TimerCallback callback, object? state, DateTimeOffset nextDueUtc, TimeSpan period) : ITimer
        {
            public DateTimeOffset NextDueUtc { get; private set; } = nextDueUtc;
            public bool Disposed { get; private set; }

            public void Fire()
            {
                if (Disposed)
                {
                    return;
                }

                NextDueUtc = period > TimeSpan.Zero ? NextDueUtc + period : DateTimeOffset.MaxValue;
                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan newPeriod) => !Disposed;

            public void Dispose() => Disposed = true;

            public ValueTask DisposeAsync()
            {
                Disposed = true;
                return ValueTask.CompletedTask;
            }
        }
    }
}
