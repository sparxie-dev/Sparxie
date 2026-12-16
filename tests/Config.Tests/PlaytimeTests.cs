using System.ComponentModel;
using Sparxie.Contracts.Models;
using Sparxie.Infrastructure.Configuration;
using Sparxie.Infrastructure.Playtime;
using Sparxie.Infrastructure.Processes;

namespace Config.Tests;

public sealed class PlaytimeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sparxie-playtime-" + Guid.NewGuid().ToString("N"));
    private string StorePath => Path.Combine(_dir, "playtime.json");

    public PlaytimeTests() => Directory.CreateDirectory(_dir);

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

    // ---- PlaytimeStore 原子持久化 ----

    [Fact]
    public void 原子持久化写入与重载保留多配置时长且不留临时文件()
    {
        var store = new PlaytimeStore(StorePath);
        var t1 = new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 5, 1, 11, 30, 0, TimeSpan.Zero);

        store.AddSeconds("genshin-cn", 1800, t1);
        store.AddSeconds("genshin-cn", 900, t2);
        store.AddSeconds("zzz-global", 45000, t2);

        Assert.True(File.Exists(StorePath));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp-*"));

        var reloaded = new PlaytimeStore(StorePath);
        var genshin = reloaded.Get("genshin-cn");
        var zzz = reloaded.Get("zzz-global");
        Assert.Equal(2700, genshin.TotalSeconds);
        Assert.Equal(t2, genshin.LastPlayedUtc);
        Assert.Equal(45000, zzz.TotalSeconds);
        Assert.Equal(t2, zzz.LastPlayedUtc);
        Assert.Equal(0, reloaded.Get("missing").TotalSeconds);
        Assert.Null(reloaded.Get("missing").LastPlayedUtc);
    }

    [Fact]
    public void 损坏或缺失的playtime文件返回空记录不崩溃()
    {
        var store = new PlaytimeStore(StorePath);
        Assert.Empty(store.LoadAll());

        File.WriteAllText(StorePath, "{ broken json");
        Assert.Empty(store.LoadAll());
        Assert.Equal(0, store.Get("p1").TotalSeconds);
    }

    [Fact]
    public void 非正增量不落盘且最后游玩时间单调不倒退()
    {
        var store = new PlaytimeStore(StorePath);
        var later = new DateTimeOffset(2026, 5, 2, 12, 0, 0, TimeSpan.Zero);
        var earlier = later.AddHours(-2);

        store.AddSeconds("p1", 0, later);
        store.AddSeconds("p1", -50, later);
        Assert.False(File.Exists(StorePath));

        store.AddSeconds("p1", 60, later);
        var after = store.AddSeconds("p1", 30, earlier);

        Assert.Equal(90, after.TotalSeconds);
        Assert.Equal(later, after.LastPlayedUtc);
    }

    [Theory]
    [InlineData(-10, "")]
    [InlineData(0, "")]
    [InlineData(1, "< 1 分钟")]
    [InlineData(59, "< 1 分钟")]
    [InlineData(60, "1 分钟")]
    [InlineData(2700, "45 分钟")]
    [InlineData(3599, "59 分钟")]
    [InlineData(3600, "1 小时")]
    [InlineData(3959, "1 小时")]
    [InlineData(3960, "1.1 小时")]
    [InlineData(45000, "12.5 小时")]
    [InlineData(360000, "100 小时")]
    public void 时长格式化覆盖全部边界(long seconds, string expected) =>
        Assert.Equal(expected, PlaytimeStore.FormatDuration(seconds));

    // ---- PlaytimeSession 60 秒心跳与防虚增 ----

    [Fact]
    public void 心跳每60秒增量提交并在退出时仅补交尾数()
    {
        var store = new PlaytimeStore(StorePath);
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero));

        using var session = new PlaytimeSession(store, "genshin-cn", clock);

        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(60, store.Get("genshin-cn").TotalSeconds);

        clock.Advance(TimeSpan.FromSeconds(60.4));
        Assert.Equal(120, store.Get("genshin-cn").TotalSeconds);

        // 保留 0.4s 亚秒余量 + 34.8s = 35.2s，退出补交 35s，不发生漂移。
        clock.Advance(TimeSpan.FromSeconds(34.8));
        var finalDelta = session.Complete();

        Assert.Equal(35, finalDelta);
        Assert.Equal(155, store.Get("genshin-cn").TotalSeconds);

        // 重复 Complete 幂等，不重复累加。
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(0, session.Complete());
        Assert.Equal(155, store.Get("genshin-cn").TotalSeconds);
    }

    [Fact]
    public void 进程中途崩溃不丢已落盘心跳也不虚增剩余时间()
    {
        var store = new PlaytimeStore(StorePath);
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero));

        var crashedSession = new PlaytimeSession(store, "hsr-cn", clock);
        clock.Advance(TimeSpan.FromSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(120, store.Get("hsr-cn").TotalSeconds);

        // 模拟崩溃：进程在 155 秒时硬终止（不再触发任何心跳或 Complete）。
        clock.DisableTimers();
        clock.Advance(TimeSpan.FromHours(4));
        Assert.Equal(120, new PlaytimeStore(StorePath).Get("hsr-cn").TotalSeconds);

        // 重启后新会话只在已落盘的 120 秒上干净累加。
        using var nextSession = new PlaytimeSession(new PlaytimeStore(StorePath), "hsr-cn", clock);
        clock.Advance(TimeSpan.FromSeconds(45));
        nextSession.Complete();
        Assert.Equal(165, new PlaytimeStore(StorePath).Get("hsr-cn").TotalSeconds);

        _ = crashedSession; // 故意不 Dispose 以模拟崩溃
    }

    [Fact]
    public void 系统休眠或时钟前跳时单次刷盘受上限截断不虚增()
    {
        var store = new PlaytimeStore(StorePath);
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));

        using var session = new PlaytimeSession(store, "zzz-cn", clock);

        // 模拟电脑休眠 5 小时后唤醒（一次性跳时，期间未触发心跳）。
        clock.JumpWallClock(TimeSpan.FromHours(5));
        var committed = session.Flush();

        Assert.Equal((long)PlaytimeSession.DefaultMaxDeltaPerFlush.TotalSeconds, committed);
        Assert.Equal(120, store.Get("zzz-cn").TotalSeconds);

        // 截断后基线已对齐到当前时刻，后续 60 秒正常只加 60 秒。
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(180, store.Get("zzz-cn").TotalSeconds);
    }

    [Fact]
    public void 系统时钟回拨时不扣减不虚增且后续恢复正常计时()
    {
        var store = new PlaytimeStore(StorePath);
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));

        using var session = new PlaytimeSession(store, "genshin-cn", clock);

        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(60, store.Get("genshin-cn").TotalSeconds);

        // 系统时间往回调 30 分钟
        clock.JumpWallClock(TimeSpan.FromMinutes(-30));
        Assert.Equal(0, session.Flush());
        Assert.Equal(60, store.Get("genshin-cn").TotalSeconds);

        // 从回拨后的新基线正常前进 60 秒
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(120, store.Get("genshin-cn").TotalSeconds);
    }

    // ---- StarwardPlaytimeBridge ----

    [Theory]
    [InlineData(GameType.Genshin, GameServer.Cn, "hk4e_cn")]
    [InlineData(GameType.Genshin, GameServer.Global, "hk4e_global")]
    [InlineData(GameType.StarRail, GameServer.Cn, "hkrpg_cn")]
    [InlineData(GameType.StarRail, GameServer.Global, "hkrpg_global")]
    [InlineData(GameType.ZenlessZoneZero, GameServer.Cn, "nap_cn")]
    [InlineData(GameType.ZenlessZoneZero, GameServer.Global, "nap_global")]
    [InlineData(GameType.Genshin, GameServer.Unknown, null)]
    [InlineData(GameType.StarRail, GameServer.Unknown, null)]
    [InlineData(GameType.ZenlessZoneZero, GameServer.Unknown, null)]
    public void 内置游戏与区服准确映射到全部6个game_biz(GameType game, GameServer server, string? expected)
    {
        Assert.Equal(expected, StarwardPlaytimeBridge.ResolveGameBiz(game, server));
        Assert.Equal(expected, StarwardPlaytimeBridge.ResolveGameBiz(GameIds.ToId(game), server));
    }

    [Fact]
    public void 按安装路径与config_ini准确区分六组内置游戏game_biz()
    {
        // 原神：国服 / 国际服可仅靠 EXE 名区分
        Assert.Equal("hk4e_cn", StarwardPlaytimeBridge.ResolveGameBiz(GameIds.Genshin, @"D:\Games\Genshin\YuanShen.exe"));
        Assert.Equal("hk4e_global", StarwardPlaytimeBridge.ResolveGameBiz(GameIds.Genshin, @"D:\Games\Genshin\GenshinImpact.exe"));

        // 星铁：靠同目录 config.ini 区分国服 / 国际服
        var hsrCnDir = Path.Combine(_dir, "hsr-cn");
        var hsrGlobalDir = Path.Combine(_dir, "hsr-global");
        Directory.CreateDirectory(hsrCnDir);
        Directory.CreateDirectory(hsrGlobalDir);
        File.WriteAllText(Path.Combine(hsrCnDir, "config.ini"), "[General]\ngame_biz=hkrpg_cn\n");
        File.WriteAllText(Path.Combine(hsrGlobalDir, "config.ini"), "[General]\ngame_biz=hkrpg_global\n");

        Assert.Equal("hkrpg_cn", StarwardPlaytimeBridge.ResolveGameBiz(GameIds.StarRail, Path.Combine(hsrCnDir, "StarRail.exe")));
        Assert.Equal("hkrpg_global", StarwardPlaytimeBridge.ResolveGameBiz(GameIds.StarRail, Path.Combine(hsrGlobalDir, "StarRail.exe")));

        // 绝区零：国服 config.ini、国际服 config.ini 与 Steam 版（国际服）
        var zzzCnDir = Path.Combine(_dir, "zzz-cn");
        var zzzGlobalDir = Path.Combine(_dir, "zzz-global");
        var zzzSteamDir = Path.Combine(_dir, "zzz-steam");
        Directory.CreateDirectory(zzzCnDir);
        Directory.CreateDirectory(zzzGlobalDir);
        Directory.CreateDirectory(zzzSteamDir);
        File.WriteAllText(Path.Combine(zzzCnDir, "config.ini"), "[General]\ngame_biz=nap_cn\n");
        File.WriteAllText(Path.Combine(zzzGlobalDir, "config.ini"), "[General]\ngame_biz=nap_global\n");
        File.WriteAllText(Path.Combine(zzzSteamDir, "steam_appid.txt"), "3921700");

        Assert.Equal("nap_cn", StarwardPlaytimeBridge.ResolveGameBiz(GameIds.ZenlessZoneZero, Path.Combine(zzzCnDir, "ZenlessZoneZero.exe")));
        Assert.Equal("nap_global", StarwardPlaytimeBridge.ResolveGameBiz(GameIds.ZenlessZoneZero, Path.Combine(zzzGlobalDir, "ZenlessZoneZero.exe")));
        Assert.Equal("nap_global", StarwardPlaytimeBridge.ResolveGameBiz(GameIds.ZenlessZoneZero, Path.Combine(zzzSteamDir, "ZenlessZoneZero.exe")));
    }

    [Theory]
    [InlineData("ext.demo.endfield")]
    [InlineData("unknownGame")]
    [InlineData("")]
    [InlineData(null)]
    public void 第三方插件与未知游戏映射为null并静默跳过(string? gameId)
    {
        Assert.Null(StarwardPlaytimeBridge.ResolveGameBiz(gameId, GameServer.Cn));
        Assert.Null(StarwardPlaytimeBridge.ResolveGameBiz(gameId, @"D:\Games\SomeGame\Game.exe"));

        var called = false;
        var ok = StarwardPlaytimeBridge.TryNotifyGameStarted(
            enabled: true,
            gameId,
            @"D:\Games\SomeGame\Game.exe",
            pid: 9876,
            openUri: _ => called = true);

        Assert.False(ok);
        Assert.False(called);
    }

    [Fact]
    public void 协议URI格式正确且无效参数返回null()
    {
        var uri = StarwardPlaytimeBridge.BuildPlaytimeUri("hk4e_cn", 12345);
        Assert.Equal("starward://playtime/hk4e_cn?pid=12345", uri?.AbsoluteUri);

        Assert.Null(StarwardPlaytimeBridge.BuildPlaytimeUri("hk4e_cn", 0));
        Assert.Null(StarwardPlaytimeBridge.BuildPlaytimeUri("hk4e_cn", -1));
        Assert.Null(StarwardPlaytimeBridge.BuildPlaytimeUri(null, 12345));
        Assert.Null(StarwardPlaytimeBridge.BuildPlaytimeUri("  ", 12345));
    }

    [Fact]
    public void 默认关闭不触发联动_开启后调用协议_缺少Starward时不抛异常()
    {
        Assert.False(new DesktopSettings().EnableStarwardPlaytime);

        Uri? launched = null;
        var disabled = StarwardPlaytimeBridge.TryNotifyGameStarted(
            enabled: false,
            GameIds.Genshin,
            @"D:\Games\YuanShen.exe",
            pid: 4321,
            openUri: uri => launched = uri);
        Assert.False(disabled);
        Assert.Null(launched);

        var enabled = StarwardPlaytimeBridge.TryNotifyGameStarted(
            enabled: true,
            GameIds.Genshin,
            @"D:\Games\YuanShen.exe",
            pid: 4321,
            openUri: uri => launched = uri);
        Assert.True(enabled);
        Assert.Equal("starward://playtime/hk4e_cn?pid=4321", launched?.AbsoluteUri);

        // 未安装 Starward：协议唤起抛 Win32Exception，应被捕获记日志而非抛出。
        string? loggedMessage = null;
        Exception? loggedException = null;
        var failed = StarwardPlaytimeBridge.TryNotifyGameStarted(
            enabled: true,
            GameIds.Genshin,
            @"D:\Games\YuanShen.exe",
            pid: 4321,
            openUri: _ => throw new Win32Exception("No application is associated with the specified file"),
            log: (msg, ex) =>
            {
                loggedMessage = msg;
                loggedException = ex;
            });

        Assert.False(failed);
        Assert.NotNull(loggedMessage);
        Assert.IsType<Win32Exception>(loggedException);
    }

    [Fact]
    public void DesktopSettings的EnableStarwardPlaytime随config持久化且旧配置缺省为false()
    {
        var configPath = Path.Combine(_dir, "config.json");
        var store = new AppConfigStore(configPath);
        var config = store.Load().Config;

        config.Desktop = new DesktopSettings { EnableStarwardPlaytime = true };
        store.Save(config);
        Assert.True(new AppConfigStore(configPath).Load().Config.Desktop!.EnableStarwardPlaytime);

        // 模拟老版本 config.json（不含 enableStarwardPlaytime 字段）
        File.WriteAllText(configPath, """{"schemaVersion":1,"profiles":[],"desktop":{"theme":"Dark"}}""");
        var legacy = new AppConfigStore(configPath).Load().Config.Desktop!;
        Assert.False(legacy.EnableStarwardPlaytime);
    }

    // ---- StarwardPlaytimeReader 只读同步 ----

    [Fact]
    public void StarwardPlaytimeReader按PlayTimeStats聚合各game_biz总时长并合并未迁移PlayTimeItem()
    {
        var dbPath = Path.Combine(_dir, "StarwardDatabase.db");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE PlayTimeStats (
                    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    GameBiz TEXT NOT NULL,
                    Pid INTEGER NOT NULL,
                    StartTime INTEGER NOT NULL,
                    EndTime INTEGER NOT NULL,
                    Interruption INTEGER NOT NULL DEFAULT 0,
                    Type INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE PlayTimeItem (
                    TimeStamp INTEGER PRIMARY KEY,
                    GameBiz TEXT NOT NULL,
                    Pid INTEGER NOT NULL,
                    State INTEGER NOT NULL,
                    CursorPos INTEGER NOT NULL,
                    Message TEXT
                );
                -- hk4e_cn: 3600s + 1800s = 5400s
                INSERT INTO PlayTimeStats (GameBiz, Pid, StartTime, EndTime) VALUES ('hk4e_cn', 1001, 1000000, 4600000);
                INSERT INTO PlayTimeStats (GameBiz, Pid, StartTime, EndTime) VALUES ('hk4e_cn', 1002, 5000000, 6800000);
                -- 异常倒挂记录（EndTime < StartTime）应被忽略
                INSERT INTO PlayTimeStats (GameBiz, Pid, StartTime, EndTime) VALUES ('hk4e_cn', 1003, 9000000, 8000000);
                -- hk4e_global: PlayTimeStats 7200s + PlayTimeItem 未迁移会话(Pid=2002) 600s = 7800s
                INSERT INTO PlayTimeStats (GameBiz, Pid, StartTime, EndTime) VALUES ('hk4e_global', 2001, 1000000, 8200000);
                -- Pid=2001 已在 PlayTimeStats 中，不应重复累加
                INSERT INTO PlayTimeItem (TimeStamp, GameBiz, Pid, State, CursorPos) VALUES (1000000, 'hk4e_global', 2001, 1, 0);
                INSERT INTO PlayTimeItem (TimeStamp, GameBiz, Pid, State, CursorPos) VALUES (8200000, 'hk4e_global', 2001, 3, 0);
                -- Pid=2002 未迁移，累加 600s
                INSERT INTO PlayTimeItem (TimeStamp, GameBiz, Pid, State, CursorPos) VALUES (9000000, 'hk4e_global', 2002, 1, 0);
                INSERT INTO PlayTimeItem (TimeStamp, GameBiz, Pid, State, CursorPos) VALUES (9600000, 'hk4e_global', 2002, 2, 0);
                """;
            cmd.ExecuteNonQuery();
        }

        var reader = new StarwardPlaytimeReader(dbPath);
        Assert.Equal(5400L, reader.TryGetTotalSeconds(GameIds.Genshin, @"D:\Games\Genshin\YuanShen.exe"));
        Assert.Equal(7800L, reader.TryGetTotalSeconds(GameIds.Genshin, @"D:\Games\Genshin\GenshinImpact.exe"));
        Assert.Null(reader.TryGetTotalSecondsByGameBiz("nap_cn"));
        Assert.Null(reader.TryGetTotalSeconds("custom-plugin-game", @"D:\Games\Custom\Game.exe"));
    }

    [Fact]
    public void StarwardPlaytimeReader在库缺失或损坏时静默降级且不创建文件()
    {
        var missingPath = Path.Combine(_dir, "missing.db");
        var missingReader = new StarwardPlaytimeReader(missingPath);
        Assert.Null(missingReader.TryGetTotalSecondsByGameBiz("hk4e_cn"));
        Assert.False(File.Exists(missingPath));

        var corruptPath = Path.Combine(_dir, "corrupt.db");
        File.WriteAllText(corruptPath, "not a sqlite database");
        string? logged = null;
        var corruptReader = new StarwardPlaytimeReader(corruptPath, log: (msg, _) => logged = msg);
        Assert.Null(corruptReader.TryGetTotalSecondsByGameBiz("hk4e_cn"));
        Assert.NotNull(logged);
    }

    [Fact]
    public void StarwardPlaytimeReader支持缓存与InvalidateCache刷新()
    {
        var dbPath = Path.Combine(_dir, "cache.db");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE PlayTimeStats (Id INTEGER PRIMARY KEY, GameBiz TEXT NOT NULL, Pid INTEGER NOT NULL, StartTime INTEGER NOT NULL, EndTime INTEGER NOT NULL);
                INSERT INTO PlayTimeStats (GameBiz, Pid, StartTime, EndTime) VALUES ('nap_cn', 1, 1000, 3601000);
                """;
            cmd.ExecuteNonQuery();
        }

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var reader = new StarwardPlaytimeReader(dbPath, timeProvider: clock, cacheTtl: TimeSpan.FromSeconds(30));
        Assert.Equal(3600L, reader.TryGetTotalSecondsByGameBiz("nap_cn"));

        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO PlayTimeStats (GameBiz, Pid, StartTime, EndTime) VALUES ('nap_cn', 2, 1000, 1801000);";
            cmd.ExecuteNonQuery();
        }

        // 缓存有效期内仍返回旧值
        Assert.Equal(3600L, reader.TryGetTotalSecondsByGameBiz("nap_cn"));
        // 主动失效后立刻读到新值
        reader.InvalidateCache();
        Assert.Equal(5400L, reader.TryGetTotalSecondsByGameBiz("nap_cn"));
    }

    [Fact]
    public void PlaytimeStore双口径格式化区分触屏与总计并在无Starward时回退()
    {
        Assert.Equal("触屏 45 分钟 · 总计 10 小时", PlaytimeStore.FormatDualDisplay(2700, 36000));
        Assert.Equal("触屏时间 45 分钟 · 总时间 10 小时（Starward）", PlaytimeStore.FormatDualTooltip(2700, 36000));
        Assert.Equal("总计 10 小时", PlaytimeStore.FormatDualDisplay(0, 36000));
        Assert.Equal("总时间 10 小时（Starward）", PlaytimeStore.FormatDualTooltip(0, 36000));
        Assert.Equal("45 分钟", PlaytimeStore.FormatDualDisplay(2700, null, prefixSingleWithLabel: false));
        Assert.Equal("已游玩 45 分钟", PlaytimeStore.FormatDualDisplay(2700, null, prefixSingleWithLabel: true));
        Assert.Equal(string.Empty, PlaytimeStore.FormatDualDisplay(0, null));
        Assert.Equal(string.Empty, PlaytimeStore.FormatDualDisplay(0, 0));
    }

    /// <summary>可控时钟与定时器：单调时钟驱动定时器，墙钟支持独立跳时/回拨，供测试确定性验证 60 秒心跳、休眠与改表。</summary>
    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc;
        private TimeSpan _monotonic = TimeSpan.Zero;
        private readonly List<ManualTimer> _timers = [];
        private bool _timersDisabled;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void JumpWallClock(TimeSpan delta) => _utcNow += delta;

        public void DisableTimers() => _timersDisabled = true;

        public void Advance(TimeSpan delta)
        {
            var targetMonotonic = _monotonic + delta;
            while (!_timersDisabled)
            {
                var next = _timers
                    .Where(t => !t.Disposed && t.NextDue <= targetMonotonic)
                    .OrderBy(t => t.NextDue)
                    .FirstOrDefault();
                if (next is null)
                {
                    break;
                }

                var step = next.NextDue - _monotonic;
                _monotonic = next.NextDue;
                _utcNow += step;
                next.Fire();
            }

            var remaining = targetMonotonic - _monotonic;
            _monotonic = targetMonotonic;
            _utcNow += remaining;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, _monotonic + dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan nextDue, TimeSpan period) : ITimer
        {
            public TimeSpan NextDue { get; private set; } = nextDue;
            public bool Disposed { get; private set; }

            public void Fire()
            {
                if (Disposed)
                {
                    return;
                }

                NextDue = period > TimeSpan.Zero ? NextDue + period : TimeSpan.MaxValue;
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
