using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sparxie.Desktop.ViewModels;
using Sparxie.Infrastructure.Plugins;
using Sparxie.Infrastructure.Update;

namespace Desktop.Tests;

public sealed class PluginMarketViewModelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sparxie-market-vm-" + Guid.NewGuid().ToString("N"));

    public PluginMarketViewModelTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 清理失败不影响结论
        }
    }

    private string PluginsRoot => Path.Combine(_root, "plugins");

    private string TrustPath => Path.Combine(_root, "plugin-trust.json");

    [Fact]
    public async Task 搜索与标签筛选_合并本地手动插件并支持中英文匹配()
    {
        // 预先放一个不在远端索引里的本地插件
        var localOnlyDir = Path.Combine(PluginsRoot, "ext.local.manual");
        Directory.CreateDirectory(localOnlyDir);
        File.WriteAllText(Path.Combine(localOnlyDir, "plugin.json"),
            """{ "id": "ext.local.manual", "displayName": "手动导入插件", "abiMajor": 1, "exeNames": ["Manual.exe"], "caps": [], "version": "0.5.0" }""");
        File.WriteAllText(Path.Combine(localOnlyDir, "module.dll"), "manual-dll");

        var pkg1 = BuildPackage("ext.acme.alpha", "1.0.0", "星穹扩展");
        var pkg2 = BuildPackage("ext.beta.gamma", "2.0.0", "终末地扩展");
        var index = new PluginRegistryIndex
        {
            SchemaVersion = 1,
            Plugins =
            [
                CreateEntry("ext.acme.alpha", "星穹扩展", "Alpha Extension", "alice", pkg1),
                CreateEntry("ext.beta.gamma", "终末地扩展", "Endfield Support", "bob", pkg2),
            ],
        };

        var (vm, _, _) = CreateMarket(index, new Dictionary<string, byte[]>());
        await vm.LoadAsync();

        Assert.Equal(PluginMarketTab.Discover, vm.SelectedTab);
        Assert.Equal(2, vm.DiscoverCount);
        Assert.Equal(1, vm.InstalledCount);
        Assert.Equal(2, vm.FilteredItems.Count);
        Assert.NotNull(vm.SelectedItem);

        // 搜索英文名与作者
        vm.SearchQuery = "Endfield";
        Assert.Equal("ext.beta.gamma", Assert.Single(vm.FilteredItems).Id);

        vm.SearchQuery = "alice";
        Assert.Equal("ext.acme.alpha", Assert.Single(vm.FilteredItems).Id);

        vm.SearchQuery = "不存在的关键词";
        Assert.Empty(vm.FilteredItems);
        Assert.True(vm.ShowEmptyState);
        Assert.Equal("没有匹配的插件", vm.EmptyStateText);

        // 切到“已安装”标签：显示本地手动插件
        vm.SearchQuery = string.Empty;
        vm.SelectedTab = PluginMarketTab.Installed;
        var localItem = Assert.Single(vm.FilteredItems);
        Assert.Equal("ext.local.manual", localItem.Id);
        Assert.Equal("未启用", localItem.StatusText);
    }

    [Fact]
    public async Task 安装与更新流程_绝不自动启用_需显式确认后才写入信任并触发Changed()
    {
        var pkgV1 = BuildPackage("ext.acme.flow", "1.0.0", "流程插件", "dll-v1");
        var pkgV2 = BuildPackage("ext.acme.flow", "1.1.0", "流程插件", "dll-v2");
        var currentIndex = new PluginRegistryIndex
        {
            SchemaVersion = 1,
            Plugins = [CreateEntry("ext.acme.flow", "流程插件", "Flow Plugin", "acme", pkgV1)],
        };
        var payloads = new Dictionary<string, byte[]>
        {
            [currentIndex.Plugins[0].Latest.DownloadUrl] = pkgV1.ZipBytes,
        };

        var (vm, plugins, trust) = CreateMarket(() => currentIndex, payloads);
        var changedCount = 0;
        plugins.Changed += () => changedCount++;

        await vm.LoadAsync();
        var item = Assert.Single(vm.FilteredItems);
        Assert.Equal(PluginMarketStatus.NotInstalled, item.MarketStatus);
        Assert.True(item.CanInstall);

        // 1. 安装 v1.0.0：下载落盘，绝不自动启用
        await vm.InstallOrUpdateAsync(item);
        Assert.Null(trust.Find("ext.acme.flow"));
        Assert.True(changedCount >= 1);

        var afterInstall = Assert.Single(vm.FilteredItems);
        Assert.Equal(PluginMarketStatus.Installed, afterInstall.MarketStatus);
        Assert.Equal(PluginAvailability.Untrusted, afterInstall.LocalAvailability);
        Assert.Equal("未启用", afterInstall.StatusText);
        Assert.True(afterInstall.CanEnable);

        // 2. 用户拒绝启用 → 仍未信任
        vm.Confirm = _ => Task.FromResult(false);
        await vm.EnableAsync(afterInstall);
        Assert.Null(trust.Find("ext.acme.flow"));

        // 3. 用户显式确认启用 → 写入信任并标为已启用
        PluginConfirmation? shownConfirm = null;
        vm.Confirm = c =>
        {
            shownConfirm = c;
            return Task.FromResult(true);
        };
        await vm.EnableAsync(afterInstall);
        Assert.NotNull(shownConfirm?.Enable);
        Assert.NotNull(trust.Find("ext.acme.flow"));
        Assert.Equal("已启用", Assert.Single(vm.FilteredItems).StatusText);

        // 4. 远端发布 v1.1.0 → 刷新后显示可更新，并透出本地已启用状态
        var entryV2 = CreateEntry("ext.acme.flow", "流程插件", "Flow Plugin", "acme", pkgV2);
        currentIndex = new PluginRegistryIndex { SchemaVersion = 1, Plugins = [entryV2] };
        payloads[entryV2.Latest.DownloadUrl] = pkgV2.ZipBytes;

        await vm.LoadAsync(forceRefresh: true);
        var updatable = Assert.Single(vm.FilteredItems);
        Assert.Equal(PluginMarketStatus.UpdateAvailable, updatable.MarketStatus);
        Assert.Equal(PluginAvailability.Ready, updatable.LocalAvailability);
        Assert.True(updatable.CanUpdate);

        // 5. 执行更新：落盘 v1.1.0 后状态变为“文件已变化”，绝不自动继承旧信任
        await vm.InstallOrUpdateAsync(updatable);
        var afterUpdate = Assert.Single(vm.FilteredItems);
        Assert.Equal(PluginMarketStatus.Installed, afterUpdate.MarketStatus);
        Assert.Equal(PluginAvailability.HashChanged, afterUpdate.LocalAvailability);
        Assert.Equal("文件已变化", afterUpdate.StatusText);
        Assert.Equal("重新确认并启用", afterUpdate.EnableLabel);

        // 6. 重新确认启用后恢复为已启用
        await vm.EnableAsync(afterUpdate);
        var enabledItem = Assert.Single(vm.FilteredItems);
        Assert.Equal(PluginAvailability.Ready, enabledItem.LocalAvailability);

        // 7. 停用与删除均复用 PluginsViewModel 边界
        vm.Disable(enabledItem);
        Assert.Null(trust.Find("ext.acme.flow"));
        var disabledItem = Assert.Single(vm.FilteredItems);
        Assert.Equal(PluginAvailability.Untrusted, disabledItem.LocalAvailability);

        await vm.DeleteAsync(disabledItem);
        Assert.False(Directory.Exists(Path.Combine(PluginsRoot, "ext.acme.flow")));
        Assert.Equal(PluginMarketStatus.NotInstalled, Assert.Single(vm.FilteredItems).MarketStatus);
    }

    [Fact]
    public async Task 打开市场后游戏启动_实时重检拦截更新不发起下载()
    {
        // 本地已安装 v1.0.0，加载市场时游戏尚未运行
        var existingDir = Path.Combine(PluginsRoot, "ext.acme.live");
        Directory.CreateDirectory(existingDir);
        File.WriteAllText(Path.Combine(existingDir, "plugin.json"),
            """{ "id": "ext.acme.live", "displayName": "实时拦截", "abiMajor": 1, "exeNames": ["LiveGame.exe"], "caps": [], "version": "1.0.0" }""");
        File.WriteAllText(Path.Combine(existingDir, "module.dll"), "old-dll");

        var pkgV2 = BuildPackage("ext.acme.live", "1.1.0", "实时拦截", "new-dll");
        var entryV2 = CreateEntry("ext.acme.live", "实时拦截", "Live", "acme", pkgV2);
        var index = new PluginRegistryIndex { SchemaVersion = 1, Plugins = [entryV2] };

        var gameRunning = false;
        var downloadHit = false;
        var mirrorsJson = JsonSerializer.Serialize(new UpdateMirrorsManifest
        {
            Mirrors = [new UpdateMirrorInfo { Id = "direct", Name = "GitHub", Prefix = string.Empty, Priority = 1 }],
        });
        var http = new HttpClient(new AsyncFakeHttpHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("index.json", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(JsonSerializer.Serialize(index, CamelCaseJson)));
            }

            if (url.EndsWith("mirrors.json", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(mirrorsJson));
            }

            downloadHit = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pkgV2.ZipBytes) });
        }));

        var (vm, _, _) = BuildMarket(http, _ => gameRunning);
        await vm.LoadAsync();
        var item = Assert.Single(vm.FilteredItems);
        Assert.False(item.IsGameRunning); // 加载时快照为 false

        // 打开市场后游戏才启动：点击更新必须实时重检并拦截
        gameRunning = true;
        await vm.InstallOrUpdateAsync(item);

        Assert.False(downloadHit);
        Assert.True(item.HasError);
        Assert.Contains("正在运行", item.Error);
        Assert.Equal("old-dll", File.ReadAllText(Path.Combine(existingDir, "module.dll")));
    }

    [Fact]
    public async Task 下载期间后台刷新重建列表_保持下载态且新条目可取消下载()
    {
        var pkg = BuildPackage("ext.acme.slow", "1.0.0", "慢速下载");
        var entry = CreateEntry("ext.acme.slow", "慢速下载", "Slow", "acme", pkg);
        var index = new PluginRegistryIndex { SchemaVersion = 1, Plugins = [entry] };
        var mirrorsJson = JsonSerializer.Serialize(new UpdateMirrorsManifest
        {
            Mirrors = [new UpdateMirrorInfo { Id = "direct", Name = "GitHub", Prefix = string.Empty, Priority = 1 }],
        });

        var downloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var http = new HttpClient(new AsyncFakeHttpHandler(async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("index.json", StringComparison.Ordinal))
            {
                return JsonResponse(JsonSerializer.Serialize(index, CamelCaseJson));
            }

            if (url.EndsWith("mirrors.json", StringComparison.Ordinal))
            {
                return JsonResponse(mirrorsJson);
            }

            downloadStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        var (vm, _, _) = BuildMarket(http);
        await vm.LoadAsync();
        var originalItem = Assert.Single(vm.FilteredItems);

        // 启动安装并等待进入下载阶段
        var installTask = vm.InstallOrUpdateAsync(originalItem);
        await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(originalItem.IsBusy);

        // 下载过程中触发刷新，重建条目实例
        await vm.LoadAsync(forceRefresh: true);
        var rebuiltItem = Assert.Single(vm.FilteredItems);
        Assert.NotSame(originalItem, rebuiltItem);
        Assert.True(rebuiltItem.IsBusy);
        Assert.True(rebuiltItem.CancelInstallCommand.CanExecute(null));

        // 通过重建后的新条目取消下载，安装任务立即收尾且新条目退出忙碌态
        rebuiltItem.CancelInstallCommand.Execute(null);
        await installTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(rebuiltItem.IsBusy);
        Assert.False(rebuiltItem.HasError);
    }

    [Fact]
    public async Task 离线缓存回退_有缓存时展示警告而不报错()
    {
        var pkg = BuildPackage("ext.acme.cache", "1.0.0", "缓存测试");
        var entry = CreateEntry("ext.acme.cache", "缓存测试", "Cache Test", "acme", pkg);
        var (onlineVm, _, _) = CreateMarket(new PluginRegistryIndex { SchemaVersion = 1, Plugins = [entry] }, new Dictionary<string, byte[]>());
        await onlineVm.LoadAsync();
        Assert.False(onlineVm.IsFromCache);

        var (offlineVm, _, _) = CreateFailingMarket();
        await offlineVm.LoadAsync();
        Assert.True(offlineVm.IsFromCache);
        Assert.True(offlineVm.HasWarning);
        Assert.False(offlineVm.HasError);
        Assert.Equal("ext.acme.cache", Assert.Single(offlineVm.FilteredItems).Id);
    }

    [Fact]
    public async Task 校验失败与网络错误_正确展示错误且不污染本地目录()
    {
        // 无缓存且远端全部失败 → 展示错误
        var (offlineVm, _, _) = CreateFailingMarket();
        await offlineVm.LoadAsync();
        Assert.True(offlineVm.HasError);
        Assert.Empty(offlineVm.FilteredItems);

        // 安装包内部哈希与索引不一致 → item.Error 显示安全校验失败，不落盘
        var pkg = BuildPackage("ext.acme.tampered", "1.0.0", "篡改演示", "real-dll");
        var entry = CreateEntry("ext.acme.tampered", "篡改演示", "Tampered", "acme", pkg);
        entry.Latest.DllSha256 = new string('f', 64);

        var index = new PluginRegistryIndex { SchemaVersion = 1, Plugins = [entry] };
        var payloads = new Dictionary<string, byte[]> { [entry.Latest.DownloadUrl] = pkg.ZipBytes };
        var (vm, _, trust) = CreateMarket(index, payloads);
        await vm.LoadAsync();

        var item = Assert.Single(vm.FilteredItems);
        await vm.InstallOrUpdateAsync(item);

        Assert.True(item.HasError);
        Assert.Contains("安全校验失败", item.Error);
        Assert.False(Directory.Exists(Path.Combine(PluginsRoot, "ext.acme.tampered")));
        Assert.Null(trust.Find("ext.acme.tampered"));
    }

    [Fact]
    public async Task 窄视口主从切换与安全外链打开()
    {
        var pkg = BuildPackage("ext.acme.nav", "1.0.0", "导航测试");
        var entry = CreateEntry("ext.acme.nav", "导航测试", "Nav", "acme", pkg);
        var (vm, _, _) = CreateMarket(new PluginRegistryIndex { SchemaVersion = 1, Plugins = [entry] }, new Dictionary<string, byte[]>());
        await vm.LoadAsync();

        var opened = new List<string>();
        vm.OpenUrl = url =>
        {
            opened.Add(url);
            return true;
        };

        // 窄视口点击条目进入详情页，点返回回到列表
        vm.IsNarrowLayout = true;
        Assert.True(vm.ShowListPane);
        Assert.False(vm.ShowDetailPane);

        var item = Assert.Single(vm.FilteredItems);
        vm.SelectItem(item);
        Assert.True(vm.IsNarrowDetailOpen);
        Assert.False(vm.ShowListPane);
        Assert.True(vm.ShowDetailPane);
        Assert.True(vm.ShowNarrowBackHeader);

        vm.CloseDetailCommand.Execute(null);
        Assert.False(vm.IsNarrowDetailOpen);
        Assert.True(vm.ShowListPane);
        Assert.False(vm.ShowDetailPane);

        // 外链策略：放行 https，拦截 http / localhost
        vm.OpenExternalUrl("https://github.com/acme/nav");
        vm.OpenExternalUrl("http://insecure.example/x");
        vm.OpenExternalUrl("https://localhost/x");
        Assert.Equal(["https://github.com/acme/nav"], opened);
    }

    private static readonly JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private (PluginMarketViewModel Market, PluginsViewModel Plugins, PluginTrustStore Trust) CreateMarket(
        PluginRegistryIndex index,
        Dictionary<string, byte[]> payloads) =>
        CreateMarket(() => index, payloads);

    private (PluginMarketViewModel Market, PluginsViewModel Plugins, PluginTrustStore Trust) CreateMarket(
        Func<PluginRegistryIndex> getIndex,
        Dictionary<string, byte[]> payloads)
    {
        var mirrorsJson = JsonSerializer.Serialize(new UpdateMirrorsManifest
        {
            Mirrors = [new UpdateMirrorInfo { Id = "direct", Name = "GitHub", Prefix = string.Empty, Priority = 1 }],
        });

        var http = new HttpClient(new FakeHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("index.json", StringComparison.Ordinal))
            {
                return JsonResponse(JsonSerializer.Serialize(getIndex(), CamelCaseJson));
            }

            if (url.EndsWith("mirrors.json", StringComparison.Ordinal))
            {
                return JsonResponse(mirrorsJson);
            }

            if (payloads.TryGetValue(url, out var bytes))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        return BuildMarket(http);
    }

    private (PluginMarketViewModel Market, PluginsViewModel Plugins, PluginTrustStore Trust) CreateFailingMarket()
    {
        var http = new HttpClient(new FakeHttpHandler(_ => throw new HttpRequestException("offline")));
        return BuildMarket(http);
    }

    private (PluginMarketViewModel Market, PluginsViewModel Plugins, PluginTrustStore Trust) BuildMarket(
        HttpClient http,
        Func<IReadOnlyList<string>, bool>? isAnyProcessRunning = null)
    {
        var trust = new PluginTrustStore(TrustPath);
        var catalog = new PluginCatalog(PluginsRoot, trust);
        var plugins = new PluginsViewModel(catalog, trust, _root);
        var indexClient = new MultiSourceUpdateClient(
            http,
            new Dictionary<UpdateSourcePreference, string>
            {
                [UpdateSourcePreference.Website] = "https://site.test/plugins/v1/",
            });
        var mirrorClient = new MultiSourceUpdateClient(
            http,
            new Dictionary<UpdateSourcePreference, string>
            {
                [UpdateSourcePreference.Website] = "https://site.test/update/v1/",
            });
        var registry = new PluginRegistryClient(_root, http, indexClient, mirrorClient, new PackageDownloader(http), isAnyProcessRunning: isAnyProcessRunning);
        var market = new PluginMarketViewModel(registry, catalog, plugins, _root, isAnyProcessRunning: isAnyProcessRunning);
        return (market, plugins, trust);
    }

    private static PluginRegistryEntry CreateEntry(string id, string zhName, string enName, string author, BuiltPackage pkg) => new()
    {
        Id = id,
        DisplayName = new LocalizedText { Zh = zhName, En = enName },
        Summary = new LocalizedText { Zh = $"{zhName}简介", En = $"{enName} summary" },
        Author = author,
        Repo = $"https://github.com/{author}/{id}",
        License = "MIT",
        AbiMajor = PluginManifest.SupportedAbiMajor,
        AbiMinor = 0,
        Caps = ["injects"],
        Latest = new PluginRegistryRelease
        {
            Version = pkg.Version,
            PublishedAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            ReleaseUrl = $"https://github.com/{author}/{id}/releases/tag/v{pkg.Version}",
            DownloadUrl = $"https://github.com/{author}/{id}/releases/download/v{pkg.Version}/{id}-{pkg.Version}.zip",
            SizeBytes = pkg.ZipBytes.Length,
            ZipSha256 = pkg.ZipSha256,
            DllSha256 = pkg.DllSha256,
            ManifestSha256 = pkg.ManifestSha256,
        },
    };

    private sealed record BuiltPackage(string Version, byte[] ZipBytes, string ZipSha256, string DllSha256, string ManifestSha256);

    private static BuiltPackage BuildPackage(string id, string version, string displayName, string dllContent = "dll-bytes")
    {
        var manifestBytes = Encoding.UTF8.GetBytes(
            $$"""{ "id": "{{id}}", "displayName": "{{displayName}}", "abiMajor": 1, "exeNames": ["SurelyNotRunning-98.exe"], "caps": ["injects"], "version": "{{version}}", "license": "MIT" }""");
        var dllBytes = Encoding.UTF8.GetBytes(dllContent);

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var mEntry = zip.CreateEntry("plugin.json");
            using (var s = mEntry.Open()) { s.Write(manifestBytes); }

            var dEntry = zip.CreateEntry("module.dll");
            using (var s = dEntry.Open()) { s.Write(dllBytes); }
        }

        var zipBytes = ms.ToArray();
        return new BuiltPackage(
            version,
            zipBytes,
            Convert.ToHexStringLower(SHA256.HashData(zipBytes)),
            Convert.ToHexStringLower(SHA256.HashData(dllBytes)),
            Convert.ToHexStringLower(SHA256.HashData(manifestBytes)));
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class AsyncFakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
