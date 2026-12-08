using System.Text.Json.Nodes;
using Sparxie.Contracts.Models;
using Sparxie.Desktop.Services;
using Sparxie.Desktop.ViewModels;
using Sparxie.Infrastructure.Zzz;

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
}
