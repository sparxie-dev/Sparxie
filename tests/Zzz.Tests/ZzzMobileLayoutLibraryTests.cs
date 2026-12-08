using System.Text.Json.Nodes;
using Sparxie.Contracts.Models;
using Sparxie.Infrastructure.Zzz;
using Xunit;

namespace Zzz.Tests;

public sealed class ZzzMobileLayoutLibraryTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"sparxie-zzz-lib-{Guid.NewGuid():N}");

    public ZzzMobileLayoutLibraryTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // 临时目录清理失败不影响测试结论
        }
    }

    private string CreateGameDir(string name = "ZZZ")
    {
        var gameDir = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(Path.Combine(gameDir, "ZenlessZoneZero_Data", "Persistent", "LocalStorage"));
        File.WriteAllText(Path.Combine(gameDir, "ZenlessZoneZero.exe"), string.Empty);
        return gameDir;
    }

    private static string WriteUsd(string gameDir, string uid, JsonObject content, DateTime? writeTimeUtc = null)
    {
        var path = Path.Combine(gameDir, "ZenlessZoneZero_Data", "Persistent", "LocalStorage", $"USD_{uid}.bin");
        SleepyCodec.WriteString(path, content.ToJsonString());
        if (writeTimeUtc is { } utc)
        {
            File.SetLastWriteTimeUtc(path, utc);
        }

        return path;
    }

    private static JsonObject ReadUsd(string path) =>
        JsonNode.Parse(SleepyCodec.ReadString(path))!.AsObject();

    [Fact]
    public void 解析目标分辨率按附加参数优先于启动设置再回退显示器实时查询()
    {
        var screenCalls = 0;
        var currentDisplay = (Width: 2560, Height: 1600);
        (int Width, int Height) ReadDisplay()
        {
            screenCalls++;
            return currentDisplay;
        }

        // 1) 未覆盖启动设置：每次实时读取显示器物理尺寸（不缓存）
        Assert.Equal((2560, 1600), ZzzMobileLayoutLibrary.ResolveTargetResolution((LaunchSettings?)null, ReadDisplay));
        currentDisplay = (1920, 1080);
        Assert.Equal((1920, 1080), ZzzMobileLayoutLibrary.ResolveTargetResolution(new LaunchSettings { Borderless = true }, ReadDisplay));
        Assert.Equal(2, screenCalls);

        // 2) 开启 LaunchSettings 覆盖（仅指定 Fullscreen 时按 EffectiveLaunch 补齐 3840×2160）
        Assert.Equal((3840, 2160), ZzzMobileLayoutLibrary.ResolveTargetResolution(new LaunchSettings { Fullscreen = false }, ReadDisplay));
        Assert.Equal((2560, 1440), ZzzMobileLayoutLibrary.ResolveTargetResolution(new LaunchSettings { Width = 2560, Height = 1440, Fullscreen = true }, ReadDisplay));
        Assert.Equal(2, screenCalls);

        // 3) ExtraArguments 中的 -screen-width / -screen-height 优先级最高，重复项取后者，忽略大小写
        var withExtra = new LaunchSettings
        {
            Width = 2560,
            Height = 1440,
            Fullscreen = true,
            ExtraArguments = "-SCREEN-WIDTH 1600 -screen-height 900 -screen-width 1920",
        };
        Assert.Equal((1920, 900), ZzzMobileLayoutLibrary.ResolveTargetResolution(withExtra, ReadDisplay));

        // 4) ExtraArguments 只覆盖单边时，另一边回退 LaunchSettings 或显示器
        Assert.Equal((2400, 1440), ZzzMobileLayoutLibrary.ResolveTargetResolution(
            new LaunchSettings { Width = 2560, Height = 1440, ExtraArguments = "-screen-width 2400" }, ReadDisplay));
        Assert.Equal((2400, 1080), ZzzMobileLayoutLibrary.ResolveTargetResolution(
            new LaunchSettings { ExtraArguments = "-screen-width 2400" }, ReadDisplay));

        // 5) LaunchSettings 出现非正宽高时回退当前显示器物理分辨率
        Assert.Equal((1920, 1080), ZzzMobileLayoutLibrary.ResolveTargetResolution(
            new LaunchSettings { Width = 0, Height = -1 }, ReadDisplay));
    }

    [Fact]
    public void 宽高比格式化与百分之一点五容差匹配及同比例择优规则准确()
    {
        Assert.Equal("16:9", ZzzMobileLayoutLibrary.FormatAspectRatio(1920, 1080));
        Assert.Equal("16:9", ZzzMobileLayoutLibrary.FormatAspectRatio(1366, 768));
        Assert.Equal("16:10", ZzzMobileLayoutLibrary.FormatAspectRatio(2560, 1600));
        Assert.Equal("21:9", ZzzMobileLayoutLibrary.FormatAspectRatio(3440, 1440));
        Assert.Equal("21:9", ZzzMobileLayoutLibrary.FormatAspectRatio(2560, 1080));
        Assert.Equal("4:3", ZzzMobileLayoutLibrary.FormatAspectRatio(2048, 1536));
        Assert.Equal("3:2", ZzzMobileLayoutLibrary.FormatAspectRatio(2880, 1920));
        Assert.Equal("20:9", ZzzMobileLayoutLibrary.FormatAspectRatio(2400, 1080));
        Assert.Equal("1.43:1", ZzzMobileLayoutLibrary.FormatAspectRatio(2388, 1668));

        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
        var lib = new ZzzMobileLayoutLibrary(Path.Combine(_tempRoot, "lib"), clock);
        var gameDir = CreateGameDir();

        var usd1280 = WriteUsd(gameDir, "1", new JsonObject { ["MobileButtonSceneLayouts"] = "layout-1280" });
        var usd2560 = WriteUsd(gameDir, "2", new JsonObject { ["MobileButtonSceneLayouts"] = "layout-2560" });
        var usd1610 = WriteUsd(gameDir, "3", new JsonObject { ["MobileButtonSceneLayouts"] = "layout-16x10" });

        lib.SaveFromAccountFile(usd1280, 1280, 720);
        clock.Advance(TimeSpan.FromMinutes(10));
        lib.SaveFromAccountFile(usd2560, 2560, 1440);
        clock.Advance(TimeSpan.FromMinutes(10));
        lib.SaveFromAccountFile(usd1610, 2560, 1600);

        // 精确命中优先于比例回退
        var exact = lib.FindBestMatch(2560, 1440);
        Assert.Equal(ZzzLayoutMatchKind.ExactResolution, exact.Kind);
        Assert.Equal("2560x1440", exact.Preset!.ResolutionKey);

        // 1366×768（1.7786）在 1.5% 容差内命中 16:9，且宽距 1280 最近
        var tolMatch = lib.FindBestMatch(1366, 768);
        Assert.Equal(ZzzLayoutMatchKind.AspectRatio, tolMatch.Kind);
        Assert.Equal("1280x720", tolMatch.Preset!.ResolutionKey);

        // 1920×1080 距 1280 与 2560 宽距同为 640：最新更新时间（2560×1440）胜出
        var tieMatch = lib.FindBestMatch(1920, 1080);
        Assert.Equal(ZzzLayoutMatchKind.AspectRatio, tieMatch.Kind);
        Assert.Equal("2560x1440", tieMatch.Preset!.ResolutionKey);

        // 16:10 不会错匹配 16:9，且 4:3 无预设时返回 None
        var ratio1610 = lib.FindBestMatch(1920, 1200);
        Assert.Equal(ZzzLayoutMatchKind.AspectRatio, ratio1610.Kind);
        Assert.Equal("2560x1600", ratio1610.Preset!.ResolutionKey);
        Assert.Equal(ZzzLayoutMatchKind.None, lib.FindBestMatch(2048, 1536).Kind);
    }

    [Fact]
    public void 启动前仅覆盖有差异账号并跳过已一致账号_保留非布局键与备份()
    {
        var lib = new ZzzMobileLayoutLibrary(Path.Combine(_tempRoot, "lib"));
        var sourceDir = CreateGameDir("ZZZ_CN");
        var targetDir = CreateGameDir("ZZZ_OS");

        var srcUsd = WriteUsd(sourceDir, "100", new JsonObject
        {
            ["MobileButtonSceneLayouts"] = new JsonObject { ["b"] = 2, ["a"] = 1 },
            ["configMobileButtons"] = "v2",
        });
        var saved = lib.SaveFromAccountFile(srcUsd, 2560, 1600);

        // 验证库文件直接兼容 ZzzMobileLayoutService.LoadLayoutPackage
        var loaded = ZzzMobileLayoutService.LoadLayoutPackage(saved.FilePath);
        Assert.Equal("100", loaded.SourceUid);
        Assert.True(loaded.ReplaceMissingKeys);
        Assert.Equal(2, loaded.Layout.Count);

        var tSame = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var tDiff = new DateTime(2026, 12, 1, 11, 0, 0, DateTimeKind.Utc);

        // UID 201：9 键内容等价（仅子对象键序不同），应跳过写入、不改 mtime、不建备份
        var usdSame = WriteUsd(targetDir, "201", new JsonObject
        {
            ["configMobileButtons"] = "v2",
            ["MobileButtonSceneLayouts"] = new JsonObject { ["a"] = 1, ["b"] = 2 },
            ["privateData"] = "keep-201",
        }, tSame);

        // UID 202：旧布局，应覆盖并备份
        var usdDiff = WriteUsd(targetDir, "202", new JsonObject
        {
            ["MobileButtonSceneLayouts"] = "old",
            ["overrideMobileButtonPositions"] = "stale-should-remove",
            ["privateData"] = "keep-202",
        }, tDiff);

        // UID 203：尚无布局键的新号，也应同步写入并保留私有数据
        var usdEmpty = WriteUsd(targetDir, "203", new JsonObject
        {
            ["privateData"] = "keep-203",
        }, tDiff);

        var snapshot = lib.PrepareForLaunch(Path.Combine(targetDir, "ZenlessZoneZero.exe"), 2560, 1600);

        Assert.Equal("2560x1600", snapshot.MatchedResolutionKey);
        Assert.Equal(2, snapshot.AppliedAccountCount);
        Assert.Equal(3, snapshot.Baselines.Count);

        // 201 未被改写
        Assert.Equal(tSame, File.GetLastWriteTimeUtc(usdSame));
        Assert.False(File.Exists($"{usdSame}.sparxie.bak"));

        // 202 与 203 已覆盖且保留其余数据并生成备份
        Assert.True(File.Exists($"{usdDiff}.sparxie.bak"));
        var merged202 = ReadUsd(usdDiff);
        Assert.Equal("v2", merged202["configMobileButtons"]!.GetValue<string>());
        Assert.False(merged202.ContainsKey("overrideMobileButtonPositions"));
        Assert.Equal("keep-202", merged202["privateData"]!.GetValue<string>());

        Assert.True(File.Exists($"{usdEmpty}.sparxie.bak"));
        var merged203 = ReadUsd(usdEmpty);
        Assert.Equal("v2", merged203["configMobileButtons"]!.GetValue<string>());
        Assert.Equal("keep-203", merged203["privateData"]!.GetValue<string>());
    }

    [Fact]
    public void 退出后忽略仅非布局键变化_仅捕获9键改动与新建账号()
    {
        var lib = new ZzzMobileLayoutLibrary(Path.Combine(_tempRoot, "lib"));
        var gameDir = CreateGameDir();
        var exe = Path.Combine(gameDir, "ZenlessZoneZero.exe");

        var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var usdA = WriteUsd(gameDir, "1001", new JsonObject
        {
            ["MobileButtonSceneLayouts"] = "initial",
            ["otherCounter"] = 1,
        }, t0);
        lib.SaveFromAccountFile(usdA, 1920, 1080);

        // 1) 仅修改非布局键且推进 mtime：已有预设且 9 键无变化 -> 不重复捕获
        var snap1 = lib.PrepareForLaunch(exe, 1920, 1080);
        WriteUsd(gameDir, "1001", new JsonObject
        {
            ["MobileButtonSceneLayouts"] = "initial",
            ["otherCounter"] = 2,
        }, t0.AddMinutes(5));
        var res1 = lib.CaptureAfterExit(exe, snap1);
        Assert.False(res1.Captured);

        // 2) 实质修改 9 键：自动捕获并更新预设
        var snap2 = lib.PrepareForLaunch(exe, 1920, 1080);
        WriteUsd(gameDir, "1001", new JsonObject
        {
            ["MobileButtonSceneLayouts"] = "edited-in-game",
            ["otherCounter"] = 3,
        }, t0.AddMinutes(10));
        var res2 = lib.CaptureAfterExit(exe, snap2);
        Assert.True(res2.Captured);
        Assert.False(res2.FromInitialSeed);
        Assert.Equal("1001", res2.SourceUid);
        Assert.Equal("edited-in-game", lib.FindBestMatch(1920, 1080).Preset!.Package.Layout["MobileButtonSceneLayouts"]!.GetValue<string>());

        // 3) 启动前 0 账号，运行期间首次登录新建 USD_<uid>.bin 且含布局键：退出后自动入库
        var freshDir = CreateGameDir("ZZZ_Fresh");
        var freshExe = Path.Combine(freshDir, "ZenlessZoneZero.exe");
        var snap3 = lib.PrepareForLaunch(freshExe, 2400, 1080);
        Assert.Empty(snap3.Baselines);
        WriteUsd(freshDir, "9009", new JsonObject
        {
            ["MobileButtonSceneLayouts"] = "fresh-phone-layout",
        }, t0.AddMinutes(20));
        var res3 = lib.CaptureAfterExit(freshExe, snap3);
        Assert.True(res3.Captured);
        Assert.Equal("9009", res3.SourceUid);
        Assert.Equal("2400x1080", res3.SavedPreset!.ResolutionKey);
    }

    [Fact]
    public void 首次无预设时仅对本局实际游玩推进修改时间的账号做零点击入库()
    {
        var lib = new ZzzMobileLayoutLibrary(Path.Combine(_tempRoot, "lib"));
        var gameDir = CreateGameDir();
        var exe = Path.Combine(gameDir, "ZenlessZoneZero.exe");

        var tOld = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var tNewerPre = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        // UID 10001 在启动前更新过，UID 20002 更旧
        WriteUsd(gameDir, "10001", new JsonObject { ["MobileButtonSceneLayouts"] = "layout-10001" }, tNewerPre);
        WriteUsd(gameDir, "20002", new JsonObject { ["MobileButtonSceneLayouts"] = "layout-20002", ["loginSeq"] = 1 }, tOld);

        // 场景 1：无任何账号推进 mtime（例如在登录界面直接退出）-> 不入库
        var snapIdle = lib.PrepareForLaunch(exe, 2560, 1600);
        Assert.Null(snapIdle.MatchedResolutionKey);
        Assert.False(lib.CaptureAfterExit(exe, snapIdle).Captured);
        Assert.Empty(lib.ListPresets());

        // 场景 2：本局登录并游玩了 UID 20002（未改布局键，但游戏回写了非布局字段导致 mtime 推进）-> 仅捕获 20002
        var snapPlay = lib.PrepareForLaunch(exe, 2560, 1600);
        WriteUsd(gameDir, "20002", new JsonObject { ["MobileButtonSceneLayouts"] = "layout-20002", ["loginSeq"] = 2 }, tNewerPre.AddMinutes(30));
        var seeded = lib.CaptureAfterExit(exe, snapPlay);
        Assert.True(seeded.Captured);
        Assert.True(seeded.FromInitialSeed);
        Assert.Equal("20002", seeded.SourceUid);
        Assert.Equal("layout-20002", lib.FindBestMatch(2560, 1600).Preset!.Package.Layout["MobileButtonSceneLayouts"]!.GetValue<string>());
    }

    [Fact]
    public void 预设增删改导出与损坏文件容错均正常并触发Changed事件()
    {
        var libDir = Path.Combine(_tempRoot, "lib");
        Directory.CreateDirectory(libDir);
        File.WriteAllText(Path.Combine(libDir, "corrupt.json"), "{ not valid json");
        File.WriteAllText(Path.Combine(libDir, "1920x1080.json"), """{"unrelated":true}""");

        var lib = new ZzzMobileLayoutLibrary(libDir);
        var changedCount = 0;
        lib.Changed += () => changedCount++;

        Assert.Empty(lib.ListPresets());

        var gameDir = CreateGameDir();
        var usd = WriteUsd(gameDir, "777", new JsonObject { ["configMobileButtons"] = "preset-777" });
        var targetUsd = WriteUsd(gameDir, "888", new JsonObject { ["configMobileButtons"] = "old-888", ["keep"] = 42 });

        var preset = lib.SaveFromAccountFile(usd, 1920, 1080);
        Assert.Equal(1, changedCount);
        Assert.Single(lib.ListPresets());

        // 应用到另一账号
        var apply = lib.ApplyPresetToAccountFile(preset, targetUsd);
        Assert.Equal("888", apply.TargetUid);
        Assert.Equal("preset-777", ReadUsd(targetUsd)["configMobileButtons"]!.GetValue<string>());
        Assert.Equal(42, ReadUsd(targetUsd)["keep"]!.GetValue<int>());

        // 导出到外部路径（含不存在父目录）
        var exported = Path.Combine(_tempRoot, "nested", "out.json");
        lib.ExportPresetToFile(preset, exported);
        Assert.Equal("777", ZzzMobileLayoutService.LoadLayoutPackage(exported).SourceUid);

        // 删除预设（含非标准文件名但内含同 width/height 的导出文件）
        Assert.True(lib.DeletePreset(1920, 1080));
        Assert.Equal(2, changedCount);
        Assert.Empty(lib.ListPresets());
        Assert.False(lib.DeletePreset(1920, 1080));
        Assert.Equal(2, changedCount);

        var customNamed = Path.Combine(libDir, "zzz-mobile-layout-1920x1080.json");
        lib.ExportPresetToFile(preset, customNamed);
        Assert.Single(lib.ListPresets());
        Assert.True(lib.DeletePreset(1920, 1080));
        Assert.Equal(3, changedCount);
        Assert.Empty(lib.ListPresets());
        Assert.False(File.Exists(customNamed));
    }

    private sealed class FixedTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public void Advance(TimeSpan delta) => _now += delta;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
