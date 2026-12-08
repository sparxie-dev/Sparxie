using Sparxie.Desktop.Services;
using Sparxie.Desktop.ViewModels;
using Sparxie.Infrastructure.Update;

namespace Desktop.Tests;

public sealed class UpdateUiViewModelTests
{
    [Fact]
    public void SettingsViewModel_默认更新偏好与持久化正确()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sparxie-desktop-update-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            var data = new DesktopDataService(configPath);
            var coordinator = new UpdateCoordinator(data);
            var vm = new SettingsViewModel(data, coordinator);

            // 默认值：自动检查开、稳定版渠道、自动更新源、自动重启关
            Assert.True(vm.AutoCheckUpdate);
            Assert.Equal(0, vm.UpdateChannelIndex);
            Assert.Equal(0, vm.UpdateSourceIndex);
            Assert.False(coordinator.AutoRestartAfterUpdate);

            vm.AutoCheckUpdate = false;
            vm.UpdateChannelIndex = 1;
            vm.UpdateSourceIndex = 2;

            var reloaded = new DesktopDataService(configPath);
            reloaded.Load();
            Assert.False(reloaded.Preferences.AutoCheckUpdate);
            Assert.Equal("Preview", reloaded.Preferences.UpdateChannel);
            Assert.Equal("JsDelivr", reloaded.Preferences.UpdateSource);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UpdateViewModel_自动重启默认关闭且忽略版本会持久化()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sparxie-desktop-update-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            var data = new DesktopDataService(configPath);
            var coordinator = new UpdateCoordinator(data);
            var checkResult = new UpdateCheckResult(
                Manifest: new UpdateManifest
                {
                    Version = "9.9.9",
                    ReleasePage = "https://github.com/sparxie-dev/Sparxie/releases/tag/v9.9.9",
                    FullPackage = new UpdatePackageInfo
                    {
                        FileName = "Sparxie-desktop-9.9.9-win-x64.zip",
                        Url = "https://github.com/sparxie-dev/Sparxie/releases/download/v9.9.9/Sparxie-desktop-9.9.9-win-x64.zip",
                        Size = 1024,
                        Sha256 = "abc",
                    },
                },
                Mirrors: UpdateConstants.DefaultMirrors,
                MergedChangelogMarkdown: "## v9.9.9\n- 测试",
                ResolvedMetadataSource: UpdateSourcePreference.Website,
                IsUpdateAvailable: true,
                IsIgnored: false);

            var vm = new UpdateViewModel(coordinator, checkResult, checkResult.MergedChangelogMarkdown);
            Assert.True(vm.HasUpdate);
            Assert.False(vm.AutoRestartAfterUpdate);

            var closed = false;
            vm.RequestClose += () => closed = true;
            vm.IgnoreVersionCommand.Execute(null);

            Assert.True(closed);
            Assert.Equal("9.9.9", data.Preferences.IgnoredUpdateVersion);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
