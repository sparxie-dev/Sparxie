using Sparxie.Desktop.ViewModels;
using Sparxie.Infrastructure.Plugins;

namespace Desktop.Tests;

/// <summary>数据目录写不进去（装在受保护目录）时，导入一开始就给出权限提示，而不是解压完才在最后一步失败。</summary>
public sealed class PluginImportDeniedTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sparxie-import-denied-" + Guid.NewGuid().ToString("N"));
    private bool _denied;

    public void Dispose()
    {
        if (_denied && OperatingSystem.IsWindows())
        {
            TestDirectoryAcl.RestoreFullControl(_root);
        }

        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task 数据目录不可写_一开始就提示权限_不解压不留暂存()
    {
        if (!OperatingSystem.IsWindows()) { return; }

        Directory.CreateDirectory(_root);
        var source = Path.Combine(Path.GetTempPath(), "sparxie-import-denied-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "plugin.json"),
            """{ "id": "ext.acme.denied", "displayName": "拒绝", "abiMajor": 1, "exeNames": ["D.exe"], "caps": [] }""");
        File.WriteAllText(Path.Combine(source, "module.dll"), "dll");

        TestDirectoryAcl.DenyWrite(_root);
        _denied = true;

        var trust = new PluginTrustStore(Path.Combine(Path.GetTempPath(), "denied-trust-" + Guid.NewGuid().ToString("N") + ".json"));
        var vm = new PluginsViewModel(new PluginCatalog(Path.Combine(_root, "plugins"), trust), trust, _root);

        await vm.ImportAsync(source);

        Assert.Contains("没有权限", vm.Message);
        Assert.Contains("管理员", vm.Message);
        Assert.True(vm.ShowStandaloneMessage);
        Assert.Empty(vm.Items);
        try { Directory.Delete(source, recursive: true); } catch (IOException) { }
    }
}
