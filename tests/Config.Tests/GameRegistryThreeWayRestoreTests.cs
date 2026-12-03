using System.Text;
using System.Text.Json.Nodes;
using Sparxie.Contracts.Models;
using Sparxie.Infrastructure.Processes;

namespace Config.Tests;

public class GameRegistryThreeWayRestoreTests
{
    private const string GenshinCn = @"Software\miHoYo\原神";
    private const string StarRailCn = @"Software\miHoYo\崩坏：星穹铁道";
    private const string StarRailGlobal = @"Software\Cognosphere\Star Rail";
    private const string GenshinGeneralData = "GENERAL_DATA_h2389025596";

    private sealed class FakeRegistry : IGameRegistry
    {
        public Dictionary<string, Dictionary<string, object>> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Action<string, string>? BeforeWrite { get; set; }

        public FakeRegistry(params string[] existing)
        {
            foreach (var key in existing)
            {
                Keys[key] = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            }
        }

        public bool KeyExists(string subKey) => Keys.ContainsKey(subKey);

        public int? GetDword(string subKey, string name) =>
            Keys.TryGetValue(subKey, out var values) && values.TryGetValue(name, out var v) && v is int i ? i : null;

        public byte[]? GetBytes(string subKey, string name) =>
            Keys.TryGetValue(subKey, out var values) && values.TryGetValue(name, out var v) ? v as byte[] : null;

        public IReadOnlyList<string> GetSubKeyNames(string subKey)
        {
            var prefix = subKey + "\\";
            return Keys.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(k => k[prefix.Length..].Split('\\')[0])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public string? GetString(string subKey, string name) =>
            Keys.TryGetValue(subKey, out var values) && values.TryGetValue(name, out var v) ? v as string : null;

        public void SetDword(string subKey, string name, int value)
        {
            BeforeWrite?.Invoke(subKey, name);
            EnsureKey(subKey)[name] = value;
        }

        public void SetBytes(string subKey, string name, byte[] value)
        {
            BeforeWrite?.Invoke(subKey, name);
            EnsureKey(subKey)[name] = value;
        }

        public void SetString(string subKey, string name, string value)
        {
            BeforeWrite?.Invoke(subKey, name);
            EnsureKey(subKey)[name] = value;
        }

        public void DeleteValue(string subKey, string name)
        {
            if (Keys.TryGetValue(subKey, out var values))
            {
                values.Remove(name);
            }
        }

        private Dictionary<string, object> EnsureKey(string subKey)
        {
            if (!Keys.TryGetValue(subKey, out var values))
            {
                values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                Keys[subKey] = values;
            }

            return values;
        }
    }

    [Theory]
    [InlineData(GameType.Genshin, @"D:\Games\YuanShen.exe", GenshinCn, GameRegistrySettings.IsFullscreen, 0, 1)]
    [InlineData(GameType.StarRail, @"D:\Games\StarRail.exe", StarRailCn, GameRegistrySettings.FullscreenMode, 3, 1)]
    public void 原神与星铁游玩期间未改动时退出全部还原(
        GameType game, string exePath, string regKey, string fullscreenName, int beforeFullscreen, int overrideFullscreen)
    {
        var registry = new FakeRegistry(regKey);
        registry.SetDword(regKey, GameRegistrySettings.ResolutionWidth, 2560);
        registry.SetDword(regKey, GameRegistrySettings.ResolutionHeight, 1440);
        registry.SetDword(regKey, fullscreenName, beforeFullscreen);
        if (game == GameType.StarRail)
        {
            registry.SetBytes(regKey, GameRegistrySettings.StarRailResolution,
                Encoding.UTF8.GetBytes("{\"width\":2560,\"height\":1440,\"isFullScreen\":false}\0"));
        }

        var (result, backup) = GameRegistrySettings.ApplyWithBackup(
            game, exePath, new LaunchSettings { Width = 1280, Height = 720, Fullscreen = true }, registry);

        Assert.True(result.Applied);
        Assert.Equal(1280, registry.GetDword(regKey, GameRegistrySettings.ResolutionWidth));
        Assert.Equal(720, registry.GetDword(regKey, GameRegistrySettings.ResolutionHeight));
        Assert.Equal(overrideFullscreen, registry.GetDword(regKey, fullscreenName));

        GameRegistrySettings.Restore(backup, registry);

        Assert.Equal(2560, registry.GetDword(regKey, GameRegistrySettings.ResolutionWidth));
        Assert.Equal(1440, registry.GetDword(regKey, GameRegistrySettings.ResolutionHeight));
        Assert.Equal(beforeFullscreen, registry.GetDword(regKey, fullscreenName));
        if (game == GameType.StarRail)
        {
            var json = JsonNode.Parse(Encoding.UTF8.GetString(registry.GetBytes(regKey, GameRegistrySettings.StarRailResolution)!).TrimEnd('\0'))!.AsObject();
            Assert.Equal(2560, json["width"]!.GetValue<int>());
            Assert.Equal(1440, json["height"]!.GetValue<int>());
            Assert.False(json["isFullScreen"]!.GetValue<bool>());
        }
    }

    [Fact]
    public void 游玩期间手动修改分辨率后退出保留新分辨率并还原未改动的全屏()
    {
        var registry = new FakeRegistry(GenshinCn);
        registry.SetDword(GenshinCn, GameRegistrySettings.ResolutionWidth, 2560);
        registry.SetDword(GenshinCn, GameRegistrySettings.ResolutionHeight, 1440);
        registry.SetDword(GenshinCn, GameRegistrySettings.IsFullscreen, 0);

        var (_, backup) = GameRegistrySettings.ApplyWithBackup(
            GameType.Genshin, @"D:\Games\YuanShen.exe",
            new LaunchSettings { Width = 1280, Height = 720, Fullscreen = true }, registry);

        // 用户在游戏内改成了 1600x900，全屏保持未动
        registry.SetDword(GenshinCn, GameRegistrySettings.ResolutionWidth, 1600);
        registry.SetDword(GenshinCn, GameRegistrySettings.ResolutionHeight, 900);

        GameRegistrySettings.Restore(backup, registry);

        Assert.Equal(1600, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionWidth));
        Assert.Equal(900, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionHeight));
        Assert.Equal(0, registry.GetDword(GenshinCn, GameRegistrySettings.IsFullscreen));
    }

    [Fact]
    public void 启动时新建的键仅在未被改动时删除已被改动时保留()
    {
        var registry = new FakeRegistry(GenshinCn);
        registry.SetDword(GenshinCn, GameRegistrySettings.ResolutionWidth, 2560);
        // ResolutionHeight 与 IsFullscreen 启动前缺失

        var (_, backup) = GameRegistrySettings.ApplyWithBackup(
            GameType.Genshin, @"D:\Games\YuanShen.exe",
            new LaunchSettings { Width = 1280, Height = 720, Fullscreen = true }, registry);

        // 用户在游戏内把 IsFullscreen 改成窗口（0），ResolutionHeight 未改
        registry.SetDword(GenshinCn, GameRegistrySettings.IsFullscreen, 0);

        GameRegistrySettings.Restore(backup, registry);

        Assert.Equal(2560, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionWidth));
        Assert.Null(registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionHeight)); // 未改动 -> 删除
        Assert.Equal(0, registry.GetDword(GenshinCn, GameRegistrySettings.IsFullscreen)); // 已被用户改动 -> 保留
    }

    [Fact]
    public void 认不出区服时国服与国际服两个键各自备份并独立还原()
    {
        // 没有启动器登记，星铁同名 EXE 认不出区服，两个键都存在
        var registry = new FakeRegistry(StarRailCn, StarRailGlobal);
        registry.SetDword(StarRailCn, GameRegistrySettings.ResolutionWidth, 2560);
        registry.SetDword(StarRailCn, GameRegistrySettings.ResolutionHeight, 1440);
        registry.SetDword(StarRailGlobal, GameRegistrySettings.ResolutionWidth, 3840);
        registry.SetDword(StarRailGlobal, GameRegistrySettings.ResolutionHeight, 2160);

        var (result, backup) = GameRegistrySettings.ApplyWithBackup(
            GameType.StarRail, @"D:\Games\StarRail.exe",
            new LaunchSettings { Width = 1280, Height = 720, Fullscreen = true }, registry);

        Assert.Equal(2, result.WrittenKeys.Count);
        Assert.Equal(1280, registry.GetDword(StarRailCn, GameRegistrySettings.ResolutionWidth));
        Assert.Equal(1280, registry.GetDword(StarRailGlobal, GameRegistrySettings.ResolutionWidth));
        Assert.Contains(backup.Entries, e => e.Key == StarRailCn && e.Name == GameRegistrySettings.ResolutionWidth && e.Value == "2560");
        Assert.Contains(backup.Entries, e => e.Key == StarRailGlobal && e.Name == GameRegistrySettings.ResolutionWidth && e.Value == "3840");

        // 游玩期间用户只在国际服键里改了宽度
        registry.SetDword(StarRailGlobal, GameRegistrySettings.ResolutionWidth, 1600);

        GameRegistrySettings.Restore(backup, registry);

        Assert.Equal(2560, registry.GetDword(StarRailCn, GameRegistrySettings.ResolutionWidth));
        Assert.Equal(1440, registry.GetDword(StarRailCn, GameRegistrySettings.ResolutionHeight));
        Assert.Null(registry.GetDword(StarRailCn, GameRegistrySettings.FullscreenMode));
        Assert.Equal(1600, registry.GetDword(StarRailGlobal, GameRegistrySettings.ResolutionWidth));
        Assert.Equal(2160, registry.GetDword(StarRailGlobal, GameRegistrySettings.ResolutionHeight));
        Assert.Null(registry.GetDword(StarRailGlobal, GameRegistrySettings.FullscreenMode));
    }

    [Fact]
    public void 认不出区服时写第二个键中断两个键都能从落盘备份回滚()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sparxie-reg-test-" + Guid.NewGuid().ToString("N"));
        var backupPath = Path.Combine(tempDir, "registry-backup-starrail.json");
        try
        {
            var registry = new FakeRegistry(StarRailCn, StarRailGlobal);
            registry.SetDword(StarRailCn, GameRegistrySettings.ResolutionWidth, 2560);
            registry.SetDword(StarRailGlobal, GameRegistrySettings.ResolutionWidth, 3840);

            // 国服键写完后，写国际服键时中断
            registry.BeforeWrite = (key, _) =>
            {
                if (key == StarRailGlobal)
                {
                    throw new IOException("模拟写入中断");
                }
            };

            Assert.Throws<IOException>(() => GameRegistrySettings.ApplyWithBackup(
                GameType.StarRail, @"D:\Games\StarRail.exe",
                new LaunchSettings { Width = 1280, Height = 720, Fullscreen = true },
                registry, backupPath, "session-two-keys"));

            // 写任何一个键之前，两个键的原值就已一起落盘
            var onDisk = GameRegistryBackup.FromJson(File.ReadAllText(backupPath))!;
            Assert.Null(onDisk.AfterEntries);
            Assert.Contains(onDisk.Entries, e => e.Key == StarRailCn && e.Value == "2560");
            Assert.Contains(onDisk.Entries, e => e.Key == StarRailGlobal && e.Value == "3840");
            Assert.Equal(1280, registry.GetDword(StarRailCn, GameRegistrySettings.ResolutionWidth));

            registry.BeforeWrite = null;
            Assert.True(GameRegistrySettings.ReconcileLeftover(backupPath, registry));
            Assert.Equal(2560, registry.GetDword(StarRailCn, GameRegistrySettings.ResolutionWidth));
            Assert.Equal(3840, registry.GetDword(StarRailGlobal, GameRegistrySettings.ResolutionWidth));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void 星铁JSON打包键值逐字段三方比对保留手动修改并还原未改动字段()
    {
        var registry = new FakeRegistry(StarRailCn);
        registry.SetDword(StarRailCn, GameRegistrySettings.ResolutionWidth, 2560);
        registry.SetDword(StarRailCn, GameRegistrySettings.ResolutionHeight, 1440);
        registry.SetDword(StarRailCn, GameRegistrySettings.FullscreenMode, 1);
        registry.SetBytes(StarRailCn, GameRegistrySettings.StarRailResolution,
            Encoding.UTF8.GetBytes("{\"width\":2560,\"height\":1440,\"isFullScreen\":true}\0"));

        var (_, backup) = GameRegistrySettings.ApplyWithBackup(
            GameType.StarRail, @"D:\Games\StarRail.exe",
            new LaunchSettings { Width = 1280, Height = 720, Fullscreen = false }, registry);

        // 模拟星铁运行期间用户在游戏内把分辨率改成了 1920x1080，未改全屏，且游戏退出时重排键序并写入新字段
        registry.SetDword(StarRailCn, GameRegistrySettings.ResolutionWidth, 1920);
        registry.SetDword(StarRailCn, GameRegistrySettings.ResolutionHeight, 1080);
        registry.SetBytes(StarRailCn, GameRegistrySettings.StarRailResolution,
            Encoding.UTF8.GetBytes("{\"extraFlag\":42,\"isFullScreen\":false,\"height\":1080,\"width\":1920}\0"));

        GameRegistrySettings.Restore(backup, registry);

        Assert.Equal(1920, registry.GetDword(StarRailCn, GameRegistrySettings.ResolutionWidth));
        Assert.Equal(1080, registry.GetDword(StarRailCn, GameRegistrySettings.ResolutionHeight));
        Assert.Equal(1, registry.GetDword(StarRailCn, GameRegistrySettings.FullscreenMode));

        var raw = registry.GetBytes(StarRailCn, GameRegistrySettings.StarRailResolution)!;
        Assert.Equal((byte)0, raw[^1]); // 保留 Unity REG_BINARY 结尾 \0
        var json = JsonNode.Parse(Encoding.UTF8.GetString(raw).TrimEnd('\0'))!.AsObject();
        Assert.Equal(1920, json["width"]!.GetValue<int>());
        Assert.Equal(1080, json["height"]!.GetValue<int>());
        Assert.True(json["isFullScreen"]!.GetValue<bool>()); // 未改动的覆盖项还原为 true
        Assert.Equal(42, json["extraFlag"]!.GetValue<int>()); // 游戏新增字段得以保留
    }

    [Fact]
    public void 嵌套JSON字符串与按entryType和key标识的数组逐项三方比对()
    {
        var beforePerf = """{"saveItems":[{"entryType":1,"index":1,"itemVersion":"CNRELWin5.0.0"},{"entryType":2,"index":2,"itemVersion":"CNRELWin5.0.0"}],"portedVersion":"CNRELWin5.0.0"}""";
        var beforeGraphics = """{"customVolatileGrades":[{"key":1,"value":2},{"key":7,"value":1}]}""";
        var beforeDoc = new JsonObject
        {
            ["enableHDR"] = false,
            ["account"] = "keep-me",
            ["globalPerfData"] = beforePerf,
            ["graphicsData"] = beforeGraphics,
        }.ToJsonString();

        // Sparxie 覆盖：enableHDR -> true；新增 hostAddedField；saveItems 中 entryType=1 index->0、entryType=2 index->1、新增 entryType=7；
        // customVolatileGrades 中 key=1 value->1、key=7 value->2、新增 key=18
        var afterPerf = """{"saveItems":[{"entryType":1,"index":0,"itemVersion":"CNRELWin5.0.0"},{"entryType":2,"index":1,"itemVersion":"CNRELWin5.0.0"},{"entryType":7,"index":1,"itemVersion":""}],"portedVersion":"CNRELWin5.0.0"}""";
        var afterGraphics = """{"customVolatileGrades":[{"key":1,"value":1},{"key":7,"value":2},{"key":18,"value":2}]}""";
        var afterDoc = new JsonObject
        {
            ["enableHDR"] = true,
            ["hostAddedField"] = "temp",
            ["account"] = "keep-me",
            ["globalPerfData"] = afterPerf,
            ["graphicsData"] = afterGraphics,
        }.ToJsonString();

        // 模拟游戏退出时整体重写：
        // - enableHDR 仍为 true（未改 -> 应还原为 false）
        // - hostAddedField 仍为 "temp"（未改 -> 应删除）
        // - account 被游戏更新为 "updated-account"（应保留）
        // - saveItems:
        //     entryType=1: index 仍为 0，但游戏更新了 itemVersion -> index 还原为 1，itemVersion 保留 "CNRELWin5.1.0"
        //     entryType=2: 用户手动改为 index=4 -> 保留 4
        //     entryType=7: 宿主新增且未改动 -> 删除
        //     entryType=99: 游戏新增 -> 保留
        // - customVolatileGrades:
        //     key=1: 未改动 -> 还原为 2
        //     key=7: 用户改为 5 -> 保留 5
        //     key=18: 宿主新增，但用户改成了 4 -> 保留 4
        var livePerf = """{"saveItems":[{"entryType":1,"index":0,"itemVersion":"CNRELWin5.1.0"},{"entryType":2,"index":4,"itemVersion":"CNRELWin5.0.0"},{"entryType":7,"index":1,"itemVersion":""},{"entryType":99,"index":3,"itemVersion":"CNRELWin5.1.0"}],"portedVersion":"CNRELWin5.1.0"}""";
        var liveGraphics = """{"customVolatileGrades":[{"key":1,"value":1},{"key":7,"value":5},{"key":18,"value":4}]}""";
        var liveDoc = new JsonObject
        {
            ["enableHDR"] = true,
            ["hostAddedField"] = "temp",
            ["account"] = "updated-account",
            ["globalPerfData"] = livePerf,
            ["graphicsData"] = liveGraphics,
        }.ToJsonString();

        var registry = new FakeRegistry(GenshinCn);
        registry.SetBytes(GenshinCn, GenshinGeneralData, Encoding.UTF8.GetBytes(beforeDoc + "\0"));

        var backup = new GameRegistryBackup();
        backup.Capture(registry, GenshinCn, [GenshinGeneralData]);

        registry.SetBytes(GenshinCn, GenshinGeneralData, Encoding.UTF8.GetBytes(afterDoc + "\0"));
        backup.CaptureAfter(registry);

        registry.SetBytes(GenshinCn, GenshinGeneralData, Encoding.UTF8.GetBytes(liveDoc + "\0"));

        backup.Restore(registry);

        var restoredRaw = registry.GetBytes(GenshinCn, GenshinGeneralData)!;
        Assert.Equal((byte)0, restoredRaw[^1]);
        var restored = JsonNode.Parse(Encoding.UTF8.GetString(restoredRaw).TrimEnd('\0'))!.AsObject();

        Assert.False(restored["enableHDR"]!.GetValue<bool>());
        Assert.False(restored.ContainsKey("hostAddedField"));
        Assert.Equal("updated-account", restored["account"]!.GetValue<string>());

        var restoredPerf = JsonNode.Parse(restored["globalPerfData"]!.GetValue<string>())!.AsObject();
        Assert.Equal("CNRELWin5.1.0", restoredPerf["portedVersion"]!.GetValue<string>());
        var saveItems = restoredPerf["saveItems"]!.AsArray();
        Assert.Equal(3, saveItems.Count);
        var item1 = saveItems.Single(n => n!["entryType"]!.GetValue<int>() == 1)!;
        Assert.Equal(1, item1["index"]!.GetValue<int>());
        Assert.Equal("CNRELWin5.1.0", item1["itemVersion"]!.GetValue<string>());
        Assert.Equal(4, saveItems.Single(n => n!["entryType"]!.GetValue<int>() == 2)!["index"]!.GetValue<int>());
        Assert.DoesNotContain(saveItems, n => n!["entryType"]!.GetValue<int>() == 7);
        Assert.Equal(3, saveItems.Single(n => n!["entryType"]!.GetValue<int>() == 99)!["index"]!.GetValue<int>());

        var restoredGraphics = JsonNode.Parse(restored["graphicsData"]!.GetValue<string>())!.AsObject();
        var grades = restoredGraphics["customVolatileGrades"]!.AsArray();
        Assert.Equal(2, grades.Single(n => n!["key"]!.GetValue<int>() == 1)!["value"]!.GetValue<int>());
        Assert.Equal(5, grades.Single(n => n!["key"]!.GetValue<int>() == 7)!["value"]!.GetValue<int>());
        Assert.Equal(4, grades.Single(n => n!["key"]!.GetValue<int>() == 18)!["value"]!.GetValue<int>());
    }

    [Fact]
    public void 字符串类型JSON注册表值支持三方逐项恢复()
    {
        var registry = new FakeRegistry(GenshinCn);
        registry.SetString(GenshinCn, "CustomJson", """{"a":1,"b":2}""");

        var backup = new GameRegistryBackup();
        backup.Capture(registry, GenshinCn, ["CustomJson"]);

        registry.SetString(GenshinCn, "CustomJson", """{"a":10,"b":20}""");
        backup.CaptureAfter(registry);

        // 运行期间只修改了 b -> 99
        registry.SetString(GenshinCn, "CustomJson", """{"a":10,"b":99}""");

        backup.Restore(registry);

        var restored = JsonNode.Parse(registry.GetString(GenshinCn, "CustomJson")!)!.AsObject();
        Assert.Equal(1, restored["a"]!.GetValue<int>());
        Assert.Equal(99, restored["b"]!.GetValue<int>());
    }

    [Fact]
    public void 写入中途崩溃未记录after时下次恢复整块回滚before并清理备份文件()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sparxie-reg-test-" + Guid.NewGuid().ToString("N"));
        var backupPath = Path.Combine(tempDir, "registry-backup-genshin.json");
        try
        {
            var registry = new FakeRegistry(GenshinCn);
            registry.SetDword(GenshinCn, GameRegistrySettings.ResolutionWidth, 2560);
            registry.SetDword(GenshinCn, GameRegistrySettings.ResolutionHeight, 1440);
            registry.SetDword(GenshinCn, GameRegistrySettings.IsFullscreen, 0);

            // 模拟写完 ResolutionWidth 后在写 ResolutionHeight 时崩溃/抛出
            registry.BeforeWrite = (_, name) =>
            {
                if (name == GameRegistrySettings.ResolutionHeight)
                {
                    throw new IOException("模拟写入中断");
                }
            };

            Assert.Throws<IOException>(() => GameRegistrySettings.ApplyWithBackup(
                GameType.Genshin, @"D:\Games\YuanShen.exe",
                new LaunchSettings { Width = 1280, Height = 720, Fullscreen = true },
                registry, backupPath, "session-crash"));

            // 备份文件已落盘，且 AfterEntries 为 null
            Assert.True(File.Exists(backupPath));
            var onDisk = GameRegistryBackup.FromJson(File.ReadAllText(backupPath))!;
            Assert.Null(onDisk.AfterEntries);
            Assert.Equal(1280, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionWidth));

            // 取消故障注入后执行恢复：应整块回滚 before 并清理备份文件
            registry.BeforeWrite = null;
            Assert.True(GameRegistrySettings.ReconcileLeftover(backupPath, registry));
            Assert.False(File.Exists(backupPath));
            Assert.Equal(2560, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionWidth));
            Assert.Equal(1440, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionHeight));
            Assert.Equal(0, registry.GetDword(GenshinCn, GameRegistrySettings.IsFullscreen));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void 代际保护防止旧会话延迟还原覆盖新会话的写入()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sparxie-reg-gen-" + Guid.NewGuid().ToString("N"));
        var backupPath = Path.Combine(tempDir, "registry-backup-genshin.json");
        try
        {
            var registry = new FakeRegistry(GenshinCn);
            registry.SetDword(GenshinCn, GameRegistrySettings.ResolutionWidth, 2560);
            registry.SetDword(GenshinCn, GameRegistrySettings.ResolutionHeight, 1440);
            registry.SetDword(GenshinCn, GameRegistrySettings.IsFullscreen, 0);

            // 会话 1 启动并写入 1280x720 全屏
            var (_, session1Backup) = GameRegistrySettings.ApplyWithBackup(
                GameType.Genshin, @"D:\Games\YuanShen.exe",
                new LaunchSettings { Width = 1280, Height = 720, Fullscreen = true },
                registry, backupPath, "session-1");

            // 会话 2 启动：先协调会话 1 遗留备份，再写入 1920x1080 窗口
            var (_, session2Backup) = GameRegistrySettings.ApplyWithBackup(
                GameType.Genshin, @"D:\Games\YuanShen.exe",
                new LaunchSettings { Width = 1920, Height = 1080, Fullscreen = false },
                registry, backupPath, "session-2");

            Assert.True(session2Backup.Generation > session1Backup.Generation);
            Assert.Equal(1920, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionWidth));
            Assert.Equal(1080, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionHeight));
            Assert.Equal(0, registry.GetDword(GenshinCn, GameRegistrySettings.IsFullscreen));

            // 会话 1 延迟还原：应被代际/会话检查拦截，不得触碰注册表和磁盘备份
            Assert.False(GameRegistrySettings.Restore(session1Backup, backupPath, registry));
            Assert.True(File.Exists(backupPath));
            Assert.Equal(1920, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionWidth));
            Assert.Equal(1080, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionHeight));

            // 会话 2 正常退出还原：应正确恢复原值并清理备份文件
            Assert.True(GameRegistrySettings.Restore(session2Backup, backupPath, registry));
            Assert.False(File.Exists(backupPath));
            Assert.Equal(2560, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionWidth));
            Assert.Equal(1440, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionHeight));
            Assert.Equal(0, registry.GetDword(GenshinCn, GameRegistrySettings.IsFullscreen));

            // 重复还原为幂等空操作，不覆盖后续外部修改
            registry.SetDword(GenshinCn, GameRegistrySettings.ResolutionWidth, 3840);
            Assert.False(GameRegistrySettings.Restore(session2Backup, backupPath, registry));
            Assert.Equal(3840, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionWidth));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void 关闭覆盖开关后启动仍会先协调并清理上次遗留的备份()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sparxie-reg-leftover-" + Guid.NewGuid().ToString("N"));
        var backupPath = Path.Combine(tempDir, "registry-backup-genshin.json");
        try
        {
            var registry = new FakeRegistry(GenshinCn);
            registry.SetDword(GenshinCn, GameRegistrySettings.ResolutionWidth, 2560);
            registry.SetDword(GenshinCn, GameRegistrySettings.ResolutionHeight, 1440);
            registry.SetDword(GenshinCn, GameRegistrySettings.IsFullscreen, 0);

            GameRegistrySettings.ApplyWithBackup(
                GameType.Genshin, @"D:\Games\YuanShen.exe",
                new LaunchSettings { Width = 1280, Height = 720, Fullscreen = true },
                registry, backupPath, "session-crashed");

            // 模拟用户关闭覆盖开关后重新启动
            var (result, backup) = GameRegistrySettings.ApplyWithBackup(
                GameType.Genshin, @"D:\Games\YuanShen.exe",
                launch: null, registry, backupPath, "session-next");

            Assert.False(result.Applied);
            Assert.True(backup.IsEmpty);
            Assert.False(File.Exists(backupPath));
            Assert.Equal(2560, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionWidth));
            Assert.Equal(1440, registry.GetDword(GenshinCn, GameRegistrySettings.ResolutionHeight));
            Assert.Equal(0, registry.GetDword(GenshinCn, GameRegistrySettings.IsFullscreen));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void 绝区零启动不再写注册表但仍先恢复旧版本遗留的备份()
    {
        const string zzzKey = @"Software\miHoYo\绝区零";
        var tempDir = Path.Combine(Path.GetTempPath(), "sparxie-reg-zzz-" + Guid.NewGuid().ToString("N"));
        var backupPath = Path.Combine(tempDir, "registry-backup-zenlessZoneZero.json");
        try
        {
            // 旧版本写过绝区零注册表后异常退出：磁盘上留着备份，注册表里还是被覆盖的值
            var registry = new FakeRegistry(zzzKey);
            registry.SetDword(zzzKey, GameRegistrySettings.ResolutionWidth, 2560);
            var leftover = new GameRegistryBackup { SessionId = "old-session", Generation = 1 };
            leftover.Capture(registry, zzzKey, [GameRegistrySettings.ResolutionWidth]);
            registry.SetDword(zzzKey, GameRegistrySettings.ResolutionWidth, 1280);
            leftover.CaptureAfter(registry);
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(backupPath, leftover.ToJson());

            var (result, backup) = GameRegistrySettings.ApplyWithBackup(
                GameType.ZenlessZoneZero, @"D:\Games\ZenlessZoneZero.exe",
                new LaunchSettings { Width = 1920, Height = 1080, Fullscreen = true },
                registry, backupPath, "session-next");

            Assert.False(result.Applied);
            Assert.True(backup.IsEmpty);
            Assert.False(File.Exists(backupPath));
            Assert.Equal(2560, registry.GetDword(zzzKey, GameRegistrySettings.ResolutionWidth)); // 遗留备份已恢复
            Assert.Null(registry.GetDword(zzzKey, GameRegistrySettings.ResolutionHeight)); // 本次没有写入
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void 真实注册表字符串读写与三方恢复往返()
    {
        var root = $@"Software\SparxieThreeWayTests\{Guid.NewGuid():N}";
        var registry = new CurrentUserGameRegistry(root);
        try
        {
            registry.SetString("game", "cfg", """{"a":1,"b":2}""");

            var backup = new GameRegistryBackup();
            backup.Capture(registry, "game", ["cfg"]);

            registry.SetString("game", "cfg", """{"a":10,"b":20}""");
            backup.CaptureAfter(registry);

            registry.SetString("game", "cfg", """{"a":10,"b":30}""");
            backup.Restore(registry);

            var restored = JsonNode.Parse(registry.GetString("game", "cfg")!)!.AsObject();
            Assert.Equal(1, restored["a"]!.GetValue<int>());
            Assert.Equal(30, restored["b"]!.GetValue<int>());
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\SparxieThreeWayTests", throwOnMissingSubKey: false);
        }
    }
}
