using System.Text.Json.Nodes;
using Sparxie.Infrastructure.Zzz;
using Xunit;

namespace Zzz.Tests;

public sealed class ZzzMobileLayoutTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"sparxie-zzz-layout-{Guid.NewGuid():N}");

    public ZzzMobileLayoutTests() => Directory.CreateDirectory(_tempRoot);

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
            // 临时目录清理失败不影响断言结果
        }
    }

    [Fact]
    public void Sleepy编解码往返保留ASCII与UTF8内容()
    {
        var path = Path.Combine(_tempRoot, "USD_10001.bin");
        const string sample = """{"MobileButtonSceneLayouts":{"battle":[1,2,3]},"note":"中文测试-布局"}""";

        SleepyCodec.WriteString(path, sample);

        Assert.Equal(sample, SleepyCodec.ReadString(path));
    }

    [Fact]
    public void Sleepy头部或尾部损坏时拒绝读取()
    {
        var badHeader = Path.Combine(_tempRoot, "corrupt.bin");
        File.WriteAllBytes(badHeader, [0x01, 0x02, 0x03, 0x04, 0x05]);
        Assert.Throws<InvalidDataException>(() => SleepyCodec.ReadString(badHeader));

        var badFooter = Path.Combine(_tempRoot, "bad_footer.bin");
        SleepyCodec.WriteString(badFooter, """{"a":1}""");
        var bytes = File.ReadAllBytes(badFooter);
        bytes[^1] = 0xFF;
        File.WriteAllBytes(badFooter, bytes);

        Assert.Throws<InvalidDataException>(() => SleepyCodec.ReadString(badFooter));
    }

    [Fact]
    public void Sleepy声明长度超过剩余流或上限时抛出InvalidDataException()
    {
        // 构造合法头部 + 声明长度 100000 但实际无后续字节的损坏流
        var validPath = Path.Combine(_tempRoot, "valid.bin");
        SleepyCodec.WriteString(validPath, "{}");
        var validBytes = File.ReadAllBytes(validPath);

        // 前 22 字节为固定 Header
        using var oversizedMs = new MemoryStream();
        using (var writer = new BinaryWriter(oversizedMs, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(validBytes, 0, 22);
            writer.Write7BitEncodedInt(100_000);
            writer.Write((byte)0x0B);
        }
        oversizedMs.Position = 0;
        Assert.Throws<InvalidDataException>(() => SleepyCodec.ReadString(oversizedMs, SleepyCodec.LocalStorageMagic));

        // 构造超过 MaxEncodedPayloadBytes (64MB) 的超大长度声明
        using var hugeMs = new MemoryStream();
        using (var writer = new BinaryWriter(hugeMs, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(validBytes, 0, 22);
            writer.Write7BitEncodedInt(int.MaxValue);
        }
        hugeMs.Position = 0;
        Assert.Throws<InvalidDataException>(() => SleepyCodec.ReadString(hugeMs, SleepyCodec.LocalStorageMagic));
    }

    [Fact]
    public void 扫描账号按修改时间倒序并忽略备份与杂项文件()
    {
        var gameDir = Path.Combine(_tempRoot, "ZenlessZoneZero Game");
        var exePath = Path.Combine(gameDir, "ZenlessZoneZero.exe");
        var localStorage = Path.Combine(gameDir, "ZenlessZoneZero_Data", "Persistent", "LocalStorage");
        Directory.CreateDirectory(localStorage);
        File.WriteAllText(exePath, string.Empty);

        var older = Path.Combine(localStorage, "USD_10001.bin");
        var newer = Path.Combine(localStorage, "USD_20002.bin");
        SleepyCodec.WriteString(older, "{}");
        SleepyCodec.WriteString(newer, "{}");
        File.WriteAllText(Path.Combine(localStorage, "USD_10001.bin.sparxie.bak"), "bak");
        SleepyCodec.WriteString(Path.Combine(localStorage, "GENERAL_DATA.bin"), "{}");
        File.WriteAllText(Path.Combine(localStorage, "USD_.bin"), "x");

        File.SetLastWriteTimeUtc(older, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(newer, new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc));

        var accounts = ZzzMobileLayoutService.DiscoverAccountFiles(exePath);

        Assert.Equal(["20002", "10001"], accounts.Select(a => a.Uid));
    }

    [Fact]
    public void 跨UID导出与覆盖仅替换9个布局键并保留其余账号数据()
    {
        var sourceUsd = Path.Combine(_tempRoot, "USD_10001001.bin");
        var targetUsd = Path.Combine(_tempRoot, "USD_99998888.bin");
        var exportJson = Path.Combine(_tempRoot, "layout.json");

        var sourceObj = new JsonObject
        {
            ["MobileButtonSceneLayouts"] = new JsonObject { ["scheme"] = "customA", ["scale"] = 1.25 },
            ["overrideMobileButtonPanels"] = new JsonArray("panel1", "panel2"),
            ["overrideMobileButtonPositions"] = new JsonObject { ["Attack"] = new JsonObject { ["x"] = 120, ["y"] = 340 } },
            ["configMobileButtonGlobal_Bangboo"] = "bangboo-v2",
            ["configMobileButtonGlobal_Battle"] = "battle-v2",
            ["configMobileButtonGlobal_Hollow"] = "hollow-v2",
            ["configMobileButtonGlobal_MainCity"] = "city-v2",
            ["configMobileButtonGlobal_TriggerTPS"] = "tps-v2",
            ["configMobileButtons"] = new JsonObject { ["opacity"] = 0.8 },
            ["accountSecretSetting"] = "source-only-should-not-export",
            ["lastLoginUid"] = 10001001,
        };
        SleepyCodec.WriteString(sourceUsd, sourceObj.ToJsonString());

        var targetObj = new JsonObject
        {
            ["MobileButtonSceneLayouts"] = new JsonObject { ["scheme"] = "old" },
            ["overrideMobileButtonPanels"] = new JsonArray("oldPanel"),
            ["configMobileButtons"] = new JsonObject { ["opacity"] = 0.3 },
            ["accountSecretSetting"] = "target-account-data-must-stay",
            ["lastLoginUid"] = 99998888,
            ["unreadMails"] = new JsonArray(101, 102),
        };
        SleepyCodec.WriteString(targetUsd, targetObj.ToJsonString());

        var exported = ZzzMobileLayoutService.ExportLayoutToFile(sourceUsd, exportJson);
        Assert.Equal("10001001", exported.SourceUid);
        Assert.Equal(9, exported.Layout.Count);
        Assert.False(exported.Layout.ContainsKey("accountSecretSetting"));

        var result = ZzzMobileLayoutService.ImportLayoutFromFile(targetUsd, exportJson);
        Assert.Equal("99998888", result.TargetUid);
        Assert.Equal(9, result.ReplacedKeys.Count);
        Assert.Equal(0, result.RemovedKeyCount);
        Assert.Equal(3, result.PreservedOtherKeyCount);
        Assert.True(File.Exists(result.BackupFilePath));

        var merged = JsonNode.Parse(SleepyCodec.ReadString(targetUsd))!.AsObject();
        foreach (var key in ZzzMobileLayoutService.LayoutKeys)
        {
            Assert.Equal(sourceObj[key]!.ToJsonString(), merged[key]!.ToJsonString());
        }

        Assert.Equal("target-account-data-must-stay", merged["accountSecretSetting"]!.GetValue<string>());
        Assert.Equal(99998888, merged["lastLoginUid"]!.GetValue<int>());
        Assert.Equal("[101,102]", merged["unreadMails"]!.ToJsonString());
    }

    [Fact]
    public void 完整快照覆盖会清理源快照缺席的旧布局键()
    {
        var sourceUsd = Path.Combine(_tempRoot, "USD_111.bin");
        var targetUsd = Path.Combine(_tempRoot, "USD_222.bin");
        var exportJson = Path.Combine(_tempRoot, "partial_snapshot.json");

        SleepyCodec.WriteString(sourceUsd, new JsonObject
        {
            ["MobileButtonSceneLayouts"] = "new-scene",
            ["configMobileButtons"] = "new-buttons",
        }.ToJsonString());
        SleepyCodec.WriteString(targetUsd, new JsonObject
        {
            ["MobileButtonSceneLayouts"] = "old-scene",
            ["overrideMobileButtonPositions"] = "stale-pos",
            ["otherData"] = true,
        }.ToJsonString());

        ZzzMobileLayoutService.ExportLayoutToFile(sourceUsd, exportJson);
        var result = ZzzMobileLayoutService.ImportLayoutFromFile(targetUsd, exportJson);

        Assert.Equal(2, result.ReplacedKeys.Count);
        Assert.Equal(1, result.RemovedKeyCount);
        Assert.Equal(1, result.PreservedOtherKeyCount);

        var merged = JsonNode.Parse(SleepyCodec.ReadString(targetUsd))!.AsObject();
        Assert.Equal("new-scene", merged["MobileButtonSceneLayouts"]!.GetValue<string>());
        Assert.False(merged.ContainsKey("overrideMobileButtonPositions"));
        Assert.True(merged["otherData"]!.GetValue<bool>());
    }

    [Fact]
    public void 扁平JSON导入仅覆盖白名单布局键并忽略其余字段()
    {
        var targetUsd = Path.Combine(_tempRoot, "USD_333.bin");
        var rawJsonPath = Path.Combine(_tempRoot, "raw_dump.json");

        SleepyCodec.WriteString(targetUsd, new JsonObject
        {
            ["configMobileButtonGlobal_Battle"] = "old-battle",
            ["overrideMobileButtonPositions"] = "keep-when-partial-raw",
            ["myAccountData"] = "safe",
        }.ToJsonString());
        File.WriteAllText(rawJsonPath, new JsonObject
        {
            ["configMobileButtonGlobal_Battle"] = "from-raw",
            ["myAccountData"] = "attacker-must-not-overwrite",
        }.ToJsonString());

        var result = ZzzMobileLayoutService.ImportLayoutFromFile(targetUsd, rawJsonPath);
        Assert.Single(result.ReplacedKeys);
        Assert.Equal(0, result.RemovedKeyCount);

        var merged = JsonNode.Parse(SleepyCodec.ReadString(targetUsd))!.AsObject();
        Assert.Equal("from-raw", merged["configMobileButtonGlobal_Battle"]!.GetValue<string>());
        Assert.Equal("keep-when-partial-raw", merged["overrideMobileButtonPositions"]!.GetValue<string>());
        Assert.Equal("safe", merged["myAccountData"]!.GetValue<string>());
    }

    [Fact]
    public void 无布局键时导出和导入均明确拒绝()
    {
        var emptyUsd = Path.Combine(_tempRoot, "USD_444.bin");
        SleepyCodec.WriteString(emptyUsd, """{"otherKey":123}""");

        Assert.Throws<InvalidOperationException>(() =>
            ZzzMobileLayoutService.ExportLayoutToFile(emptyUsd, Path.Combine(_tempRoot, "out.json")));

        var invalidImport = Path.Combine(_tempRoot, "invalid.json");
        File.WriteAllText(invalidImport, """{"unrelated":true}""");
        Assert.Throws<InvalidDataException>(() =>
            ZzzMobileLayoutService.ImportLayoutFromFile(emptyUsd, invalidImport));
    }
}
