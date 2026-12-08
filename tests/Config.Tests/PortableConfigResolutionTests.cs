using Sparxie.Contracts.Models;
using Sparxie.Infrastructure.Configuration;

namespace Config.Tests;

/// <summary>
/// 便携自包含目录配置解析：无论从任意独立目录还是壳启动器的 app-&lt;版本&gt; 子目录运行，
/// 都只读写邻近的 config.json，不依赖当前工作目录，也不悄悄落到 AppData。
/// </summary>
public sealed class PortableConfigResolutionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sparxie-portable-" + Guid.NewGuid().ToString("N"));

    public PortableConfigResolutionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void 任意自包含便携目录解析到自身并读写同目录config()
    {
        var portableDir = Path.Combine(_root, "便携目录 Sparxie");
        var unrelatedCwd = Path.Combine(_root, "other-cwd");
        Directory.CreateDirectory(portableDir);
        Directory.CreateDirectory(unrelatedCwd);

        var resolved = AppDataDirectory.Resolve(portableDir + Path.DirectorySeparatorChar);
        Assert.Equal(portableDir, resolved);

        var configPath = Path.Combine(resolved, "config.json");
        var originalStore = new AppConfigStore(configPath);
        originalStore.Save(new AppConfig
        {
            SelectedProfileId = "portable-1",
            Desktop = new DesktopSettings { Theme = "Light", SelectedGame = GameIds.StarRail },
            Profiles =
            [
                new GameProfile
                {
                    Id = "portable-1",
                    DisplayName = "便携星铁",
                    Game = GameIds.StarRail,
                    ExecutablePath = @"E:\Games\StarRail\StarRail.exe",
                    Hoyo = new HoyoProfileSettings { TargetFps = 144 },
                },
            ],
        });

        // 即使工作目录切到别处，按便携目录解析出的路径仍精准读取同目录 config.json
        var previousCwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = unrelatedCwd;
            var loaded = new AppConfigStore(Path.Combine(AppDataDirectory.Resolve(portableDir), "config.json")).Load();

            Assert.Equal(ConfigLoadState.Loaded, loaded.State);
            Assert.Equal("portable-1", loaded.Config.SelectedProfileId);
            Assert.Equal("Light", loaded.Config.Desktop?.Theme);
            Assert.Equal(144, Assert.Single(loaded.Config.Profiles).Hoyo!.TargetFps);
            Assert.False(File.Exists(Path.Combine(unrelatedCwd, "config.json")));
        }
        finally
        {
            Environment.CurrentDirectory = previousCwd;
        }
    }

    [Fact]
    public void 壳启动器app版本目录解析到上一级根目录_配置跨版本保留()
    {
        var portableRoot = Path.Combine(_root, "SparxieRelease");
        var appDir = Path.Combine(portableRoot, "app-1.2.3");
        var upperCaseDir = Path.Combine(portableRoot, "APP-2.0.0-preview.1") + "/";
        Directory.CreateDirectory(appDir);

        Assert.Equal(portableRoot, AppDataDirectory.Resolve(appDir));
        Assert.Equal(portableRoot, AppDataDirectory.Resolve(appDir + Path.DirectorySeparatorChar));
        Assert.Equal(portableRoot, AppDataDirectory.Resolve(upperCaseDir));

        var configPath = Path.Combine(AppDataDirectory.Resolve(appDir), "config.json");
        var store = new AppConfigStore(configPath);
        var loaded = store.Load();
        Assert.Equal(ConfigLoadState.CreatedNew, loaded.State);
        Assert.True(File.Exists(Path.Combine(portableRoot, "config.json")));
        Assert.False(File.Exists(Path.Combine(appDir, "config.json")));
    }

    [Fact]
    public void 默认解析始终锚定当前程序目录而不是AppData或当前工作目录()
    {
        var resolved = AppDataDirectory.Resolve();
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        Assert.Equal(AppDataDirectory.Resolve(AppContext.BaseDirectory), resolved);
        Assert.DoesNotContain(Path.Combine(appData, "Sparxie"), resolved, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Path.Combine(localAppData, "Sparxie"), resolved, StringComparison.OrdinalIgnoreCase);
    }
}
