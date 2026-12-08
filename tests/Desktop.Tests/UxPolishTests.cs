using Sparxie.Desktop.Services;
using Sparxie.Desktop.ViewModels;
using Windows.UI;

namespace Desktop.Tests;

public sealed class UxPolishTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sparxie-ux-" + Guid.NewGuid().ToString("N"));

    public UxPolishTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string CreateFile(string name, byte[]? content = null)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, content ?? [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0, 1]);
        return path;
    }

    private static byte[] SolidBgra(byte r, byte g, byte b, int pixels = 16)
    {
        var data = new byte[pixels * 4];
        for (var i = 0; i < data.Length; i += 4)
        {
            data[i] = b;
            data[i + 1] = g;
            data[i + 2] = r;
            data[i + 3] = 255;
        }

        return data;
    }

    [Theory]
    [InlineData(1280, 480)]
    [InlineData(800, 480)]
    [InlineData(640, 480)]
    [InlineData(639, 615)]
    [InlineData(500, 476)]
    [InlineData(400, 376)]
    [InlineData(324, 300)]
    [InlineData(310, 300)]
    [InlineData(260, 260)]
    [InlineData(0, 480)]
    [InlineData(-120, 480)]
    public void 抽屉宽度按窗口宽度自适应_宽窗固定480_窄窗降级近全宽且不溢出(double windowWidth, double expected)
    {
        Assert.Equal(expected, SettingsPanelState.ComputeDrawerWidth(windowWidth));
    }

    [Fact]
    public void 抽屉宽度遇到非法浮点值回退默认宽度()
    {
        Assert.Equal(SettingsPanelState.DefaultDrawerWidth, SettingsPanelState.ComputeDrawerWidth(double.NaN));
        Assert.Equal(SettingsPanelState.DefaultDrawerWidth, SettingsPanelState.ComputeDrawerWidth(double.PositiveInfinity));
    }

    [Fact]
    public async Task 本地自定义图片和视频可识别且本地视频无需下载()
    {
        var image = CreateFile("wall.png");
        var video = CreateFile("loop.mp4");
        var unsupported = CreateFile("note.txt");
        var empty = CreateFile("empty.jpg", []);

        var imageItem = GameBackgroundService.TryCreateCustomBackground(image);
        Assert.NotNull(imageItem);
        Assert.Equal(GameBackgroundService.CustomBackgroundId, imageItem.Id);
        Assert.Equal(image, imageItem.ImagePath);
        Assert.False(imageItem.HasVideo);

        var videoItem = GameBackgroundService.TryCreateCustomBackground(video);
        Assert.NotNull(videoItem);
        Assert.Equal(string.Empty, videoItem.ImagePath);
        Assert.Equal(video, videoItem.VideoUrl);
        Assert.True(videoItem.HasVideo);
        Assert.Equal(video, await new GameBackgroundService().EnsureVideoAsync(videoItem));

        Assert.Null(GameBackgroundService.TryCreateCustomBackground(unsupported));
        Assert.Null(GameBackgroundService.TryCreateCustomBackground(empty));
        Assert.Null(GameBackgroundService.TryCreateCustomBackground(Path.Combine(_dir, "missing.png")));
    }

    [Fact]
    public void 自定义背景文件被独占锁住无法读取时静默回退默认背景()
    {
        var locked = CreateFile("locked.png");
        var fallback = CreateFile("game.img");
        GameBackgroundItem[] gameItems = [new("g1", fallback, null)];

        using var exclusive = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var resolved = GameBackgroundService.ResolveEffectiveBackgrounds(gameItems, locked, useSingleBackground: false);

        Assert.Single(resolved);
        Assert.Equal("g1", resolved[0].Id);
        Assert.Equal(fallback, resolved[0].ImagePath);
    }

    [Fact]
    public void 自定义背景与只用一张背景解析顺序正确_缺失时静默回退()
    {
        var custom = CreateFile("custom.webp");
        var g1 = CreateFile("g1.img");
        var g2 = CreateFile("g2.img");
        var pinned = CreateFile("pinned.img");
        GameBackgroundItem[] gameItems = [new("1", g1, null), new("2", g2, null)];
        var pinnedItem = new GameBackgroundItem("p", pinned, null);

        // 自定义背景存在时优先展示该单张文件
        var withCustom = GameBackgroundService.ResolveEffectiveBackgrounds(gameItems, custom, useSingleBackground: false, "2", pinnedItem);
        Assert.Single(withCustom);
        Assert.Equal(custom, withCustom[0].ImagePath);

        // 自定义文件丢失 + 开启单背景：保留已锁定的单张背景
        var missingCustomSingle = GameBackgroundService.ResolveEffectiveBackgrounds(gameItems, Path.Combine(_dir, "gone.png"), useSingleBackground: true, "2", pinnedItem);
        Assert.Single(missingCustomSingle);
        Assert.Equal("p", missingCustomSingle[0].Id);

        // 开启单背景且尚未锁定：从当前游戏记住的那张取单张
        var firstSingle = GameBackgroundService.ResolveEffectiveBackgrounds(gameItems, null, useSingleBackground: true, "2", pinnedBackground: null);
        Assert.Single(firstSingle);
        Assert.Equal("2", firstSingle[0].Id);

        // 锁定文件被删后回退到游戏背景
        File.Delete(pinned);
        var fallbackFromGonePin = GameBackgroundService.ResolveEffectiveBackgrounds(gameItems, null, useSingleBackground: true, "1", pinnedItem);
        Assert.Single(fallbackFromGonePin);
        Assert.Equal("1", fallbackFromGonePin[0].Id);

        // 未设置自定义背景且未开启单背景：保留游戏全部背景
        var normal = GameBackgroundService.ResolveEffectiveBackgrounds(gameItems, null, useSingleBackground: false, "2", pinnedItem);
        Assert.Equal(2, normal.Count);
    }

    [Fact]
    public void 自定义背景与单背景开关写入config并可恢复默认()
    {
        var configPath = Path.Combine(_dir, "config.json");
        var customImage = CreateFile("bg.jpg");
        var data = new DesktopDataService(configPath);
        data.Load();
        var settings = new SettingsViewModel(data);
        var home = new HomeViewModel(data, new LauncherService());
        settings.Saved += home.NotifyBackgroundPreferencesChanged;

        Assert.False(settings.HasCustomBackground);
        Assert.False(settings.ResetCustomBackgroundCommand.CanExecute(null));
        Assert.False(settings.UseSingleBackground);

        settings.CustomBackgroundPath = customImage;
        settings.UseSingleBackground = true;

        Assert.True(settings.HasCustomBackground);
        Assert.True(settings.ResetCustomBackgroundCommand.CanExecute(null));
        Assert.Equal("bg.jpg", settings.CustomBackgroundDisplayName);
        Assert.Equal(customImage, home.BackgroundPath);
        Assert.True(home.IsUsingCustomBackground);

        var reloaded = new DesktopDataService(configPath);
        reloaded.Load();
        var reloadedSettings = new SettingsViewModel(reloaded);
        Assert.Equal(customImage, reloadedSettings.CustomBackgroundPath);
        Assert.True(reloadedSettings.UseSingleBackground);

        // 渲染/解码失败时静默回退，不清除用户已保存的路径配置
        home.FallbackFromBrokenCustomBackground();
        Assert.False(home.IsUsingCustomBackground);
        Assert.Equal(customImage, settings.CustomBackgroundPath);

        settings.ResetCustomBackgroundCommand.Execute(null);
        Assert.Null(settings.CustomBackgroundPath);
        Assert.False(settings.HasCustomBackground);
        Assert.False(settings.ResetCustomBackgroundCommand.CanExecute(null));

        // 指向不存在的文件时，UI 文案提示已回退且不抛出异常
        settings.CustomBackgroundPath = Path.Combine(_dir, "deleted.png");
        Assert.Contains("已回退默认背景", settings.CustomBackgroundDisplayName);
        Assert.False(home.IsUsingCustomBackground);
    }

    [Fact]
    public void 浅色和纯白背景启用遮罩并保持启动按钮与强调色满足WCAG对比度()
    {
        var white = AccentColorExtractor.AnalyzePixels(SolidBgra(255, 255, 255));
        Assert.Equal(AccentColorExtractor.Fallback, white.Accent);
        Assert.True(white.IsBrightBackground);
        Assert.True(white.ScrimOpacity >= 0.8);

        var brightYellow = AccentColorExtractor.AnalyzePixels(SolidBgra(255, 255, 210));
        Assert.True(brightYellow.IsBrightBackground);
        Assert.True(brightYellow.ScrimOpacity >= 0.7);
        Assert.True(AccentColorExtractor.RelativeLuminance(brightYellow.Accent) < 0.65);

        var dark = AccentColorExtractor.AnalyzePixels(SolidBgra(18, 28, 46));
        Assert.False(dark.IsBrightBackground);
        Assert.Equal(0, dark.ScrimOpacity);
        Assert.True(AccentColorExtractor.RelativeLuminance(dark.Accent) > 0.03);

        // 遍历全色相：深浅背景下的强调色与启动按钮三态文字均满足 WCAG AA (>= 4.5)
        for (var hue = 0; hue < 360; hue += 15)
        {
            var radians = hue * Math.PI / 180.0;
            var r = (byte)Math.Clamp((int)((Math.Cos(radians) * 0.5 + 0.5) * 255), 0, 255);
            var g = (byte)Math.Clamp((int)((Math.Cos(radians - 2 * Math.PI / 3) * 0.5 + 0.5) * 255), 0, 255);
            var b = (byte)Math.Clamp((int)((Math.Cos(radians - 4 * Math.PI / 3) * 0.5 + 0.5) * 255), 0, 255);
            var analysis = AccentColorExtractor.AnalyzePixels(SolidBgra(r, g, b));

            var (accentBg, accentFg) = AccentColorExtractor.EnsureReadablePair(analysis.Accent);
            Assert.True(AccentColorExtractor.ContrastRatio(accentBg, accentFg) >= 4.5);

            foreach (var isBright in new[] { false, true })
            {
                var palette = AccentColorExtractor.ComputeStartButtonPalette(analysis.Accent, isBright);
                Assert.True(AccentColorExtractor.ContrastRatio(palette.Background, palette.Foreground) >= 4.5);
                Assert.True(AccentColorExtractor.ContrastRatio(palette.Hover, palette.HoverForeground) >= 4.5);
                Assert.True(AccentColorExtractor.ContrastRatio(palette.Pressed, palette.PressedForeground) >= 4.5);
                if (isBright)
                {
                    // 浅色壁纸上的主按钮不可退化成近白色
                    Assert.True(AccentColorExtractor.RelativeLuminance(palette.Background) < 0.45);
                }
            }
        }
    }
}
