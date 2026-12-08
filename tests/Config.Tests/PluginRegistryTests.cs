using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sparxie.Infrastructure.Plugins;
using Sparxie.Infrastructure.Update;

namespace Config.Tests;

public sealed class PluginRegistryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sparxie-plugin-registry-" + Guid.NewGuid().ToString("N"));

    public PluginRegistryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响测试结论
        }
    }

    private string PluginsRoot => Path.Combine(_root, "plugins");

    private string StagingRoot => Path.Combine(_root, "plugin-staging");

    private string TrustPath => Path.Combine(_root, "plugin-trust.json");

    [Fact]
    public async Task 拉取v1索引_完整解析字段并拒绝不支持的schemaVersion()
    {
        var pkg = BuildPluginPackage("ext.skyhua0224.endfield", "0.1.1", "终末地");
        var json = $$"""
        {
          "schemaVersion": 1,
          "plugins": [
            {
              "id": "ext.skyhua0224.endfield",
              "displayName": { "zh": "明日方舟：终末地", "en": "Arknights: Endfield" },
              "summary": { "zh": "触屏与帧率支持插件", "en": "Touch and FPS support plugin" },
              "author": "skyhua0224",
              "repo": "https://github.com/skyhua0224/sparxie-endfield",
              "homepage": "https://github.com/skyhua0224/sparxie-endfield#readme",
              "license": "MIT",
              "abiMajor": 1,
              "abiMinor": 1,
              "caps": ["injects", "hotParams", "disableTouchUi"],
              "iconUrl": "https://raw.githubusercontent.com/skyhua0224/sparxie-endfield/main/icon.png",
              "privacyNote": { "zh": "不上传用户数据", "en": "No telemetry" },
              "latest": {
                "version": "0.1.1",
                "publishedAt": "2026-11-28T02:38:54Z",
                "releaseUrl": "https://github.com/skyhua0224/sparxie-endfield/releases/tag/v0.1.1",
                "downloadUrl": "https://github.com/skyhua0224/sparxie-endfield/releases/download/v0.1.1/ext.skyhua0224.endfield-0.1.1.zip",
                "sizeBytes": {{pkg.ZipBytes.Length}},
                "zipSha256": "{{pkg.ZipSha256}}",
                "dllSha256": "{{pkg.DllSha256}}",
                "manifestSha256": "{{pkg.ManifestSha256}}"
              }
            }
          ]
        }
        """;

        var client = CreateClient(_ => JsonResponse(json));
        var result = await client.FetchIndexAsync();

        Assert.False(result.FromCache);
        Assert.Equal(UpdateSourcePreference.Website, result.Source);
        var entry = Assert.Single(result.Index.Plugins);
        Assert.Equal("ext.skyhua0224.endfield", entry.Id);
        Assert.Equal("明日方舟：终末地", entry.DisplayName.Resolve(preferZh: true));
        Assert.Equal("Arknights: Endfield", entry.DisplayName.Resolve(preferZh: false));
        Assert.Equal("不上传用户数据", entry.PrivacyNote?.Resolve());
        Assert.Equal(["injects", "hotParams", "disableTouchUi"], entry.Caps);
        Assert.Equal("0.1.1", entry.Latest.Version);
        Assert.True(File.Exists(client.CacheFilePath));

        var v2Client = CreateClient(_ => JsonResponse("""{ "schemaVersion": 2, "plugins": [] }"""));
        await Assert.ThrowsAsync<InvalidDataException>(() => v2Client.FetchIndexAsync());
    }

    [Theory]
    [InlineData("repo", "http://github.com/acme/demo")]
    [InlineData("homepage", "https://127.0.0.1/home")]
    [InlineData("iconUrl", "https://192.168.1.10/icon.png")]
    [InlineData("releaseUrl", "https://localhost/releases/v1")]
    [InlineData("downloadUrl", "file:///C:/evil.zip")]
    public async Task URL校验_拒绝非https和本机内网地址且不发起下载(string field, string badUrl)
    {
        var pkg = BuildPluginPackage("ext.acme.demo", "1.0.0", "演示");
        var entry = CreateEntry("ext.acme.demo", pkg);
        switch (field)
        {
            case "repo": entry.Repo = badUrl; break;
            case "homepage": entry.Homepage = badUrl; break;
            case "iconUrl": entry.IconUrl = badUrl; break;
            case "releaseUrl": entry.Latest.ReleaseUrl = badUrl; break;
            case "downloadUrl": entry.Latest.DownloadUrl = badUrl; break;
        }

        Assert.False(entry.IsValid(out _));

        // 索引拉取会自动过滤掉非法 URL 条目
        var indexJson = JsonSerializer.Serialize(new PluginRegistryIndex { SchemaVersion = 1, Plugins = [entry] }, CamelCaseJson);
        var filterClient = CreateClient(_ => JsonResponse(indexJson));
        var fetched = await filterClient.FetchIndexAsync();
        Assert.Empty(fetched.Index.Plugins);

        // 直接传入下载安装时也会在发请求前拒绝
        var hitNetwork = false;
        var installClient = CreateClient(_ =>
        {
            hitNetwork = true;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var install = await installClient.DownloadAndInstallAsync(entry, PluginsRoot, StagingRoot);
        Assert.False(install.Success);
        Assert.Equal(PluginMarketInstallFailure.InvalidEntry, install.Failure);
        Assert.False(hitNetwork);
    }

    [Fact]
    public async Task 多源故障转移并写缓存_离线时回退到缓存()
    {
        var pkg = BuildPluginPackage("ext.acme.cached", "1.0.0", "缓存演示");
        var entry = CreateEntry("ext.acme.cached", pkg);
        var indexJson = JsonSerializer.Serialize(new PluginRegistryIndex { SchemaVersion = 1, Plugins = [entry] }, CamelCaseJson);

        // 1. Website 502 → 自动切到 JsDelivr 成功并落盘缓存
        var failoverClient = CreateClient(req =>
        {
            var url = req.RequestUri!.ToString();
            return url.StartsWith("https://site.test/", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.BadGateway)
                : JsonResponse(indexJson);
        });

        var online = await failoverClient.FetchIndexAsync();
        Assert.False(online.FromCache);
        Assert.Equal(UpdateSourcePreference.JsDelivr, online.Source);
        Assert.Single(online.Index.Plugins);
        Assert.NotNull(failoverClient.TryLoadCachedIndex());

        // 2. 全部远端源不可达 → 回退本地缓存
        var offlineClient = CreateClient(_ => throw new HttpRequestException("offline"));
        var offline = await offlineClient.FetchIndexAsync();
        Assert.True(offline.FromCache);
        Assert.Null(offline.Source);
        Assert.NotNull(offline.Warning);
        Assert.Equal("ext.acme.cached", Assert.Single(offline.Index.Plugins).Id);
    }

    [Fact]
    public async Task 下载安装_镜像校验失败自动故障转移_成功后不自动启用且清理暂存()
    {
        var pkg = BuildPluginPackage("ext.acme.good", "1.2.0", "正常插件");
        var entry = CreateEntry("ext.acme.good", pkg);
        var mirrorsJson = JsonSerializer.Serialize(new UpdateMirrorsManifest
        {
            Mirrors =
            [
                new UpdateMirrorInfo { Id = "bad", Name = "坏镜像", Prefix = "https://bad-mirror.test/", Priority = 1 },
                new UpdateMirrorInfo { Id = "direct", Name = "GitHub", Prefix = string.Empty, Priority = 2 },
            ],
        });

        var client = CreateClient(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("mirrors.json", StringComparison.Ordinal))
            {
                return JsonResponse(mirrorsJson);
            }

            if (url.StartsWith("https://bad-mirror.test/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("corrupted-zip")) };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pkg.ZipBytes) };
        });

        var result = await client.DownloadAndInstallAsync(entry, PluginsRoot, StagingRoot);

        Assert.True(result.Success, result.Message);
        Assert.Equal("ext.acme.good", result.Id);
        Assert.True(File.Exists(Path.Combine(PluginsRoot, "ext.acme.good", "module.dll")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(StagingRoot));

        // 安全红线：下载安装绝不写 plugin-trust.json，扫描结果必须为 Untrusted
        var trust = new PluginTrustStore(TrustPath);
        Assert.Null(trust.Find("ext.acme.good"));
        var scanned = Assert.Single(new PluginCatalog(PluginsRoot, trust).Scan());
        Assert.Equal(PluginAvailability.Untrusted, scanned.Availability);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("version")]
    [InlineData("dllSha256")]
    [InlineData("manifestSha256")]
    public async Task 交叉校验不匹配时中止安装_不写plugins目录并清理暂存(string mismatchField)
    {
        var pkg = BuildPluginPackage("ext.acme.verify", "1.0.0", "校验插件");
        var entry = CreateEntry("ext.acme.verify", pkg);
        var wrongHash = new string('a', 64);

        switch (mismatchField)
        {
            case "id":
                // zip 内实际是 ext.acme.verify，但索引宣称是 ext.acme.expected
                entry.Id = "ext.acme.expected";
                break;
            case "version":
                entry.Latest.Version = "2.0.0";
                break;
            case "dllSha256":
                entry.Latest.DllSha256 = wrongHash;
                break;
            case "manifestSha256":
                entry.Latest.ManifestSha256 = wrongHash;
                break;
        }

        var client = CreateClient(req =>
            req.RequestUri!.ToString().EndsWith("mirrors.json", StringComparison.Ordinal)
                ? JsonResponse(JsonSerializer.Serialize(new UpdateMirrorsManifest
                {
                    Mirrors = [new UpdateMirrorInfo { Id = "direct", Name = "GitHub", Prefix = string.Empty, Priority = 1 }],
                }))
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pkg.ZipBytes) });

        var result = await client.DownloadAndInstallAsync(entry, PluginsRoot, StagingRoot);

        Assert.False(result.Success);
        Assert.Equal(PluginMarketInstallFailure.VerificationMismatch, result.Failure);
        Assert.False(Directory.Exists(Path.Combine(PluginsRoot, "ext.acme.verify")));
        Assert.False(Directory.Exists(Path.Combine(PluginsRoot, "ext.acme.expected")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(StagingRoot));
    }

    [Fact]
    public async Task ABI高于宿主支持版本时拒绝下载()
    {
        var pkg = BuildPluginPackage("ext.acme.future", "1.0.0", "未来插件");
        var entry = CreateEntry("ext.acme.future", pkg);
        entry.AbiMajor = PluginManifest.SupportedAbiMajor + 1;

        var hitNetwork = false;
        var client = CreateClient(_ =>
        {
            hitNetwork = true;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var result = await client.DownloadAndInstallAsync(entry, PluginsRoot, StagingRoot);
        Assert.False(result.Success);
        Assert.Equal(PluginMarketInstallFailure.AbiTooNew, result.Failure);
        Assert.False(hitNetwork);
    }

    [Fact]
    public async Task 下载期间游戏启动_提交前二次检查拦截并清理暂存()
    {
        // 先安装 v1.0.0 到本地目录
        var oldDir = Path.Combine(PluginsRoot, "ext.acme.running");
        Directory.CreateDirectory(oldDir);
        File.WriteAllText(Path.Combine(oldDir, "plugin.json"),
            """{ "id": "ext.acme.running", "displayName": "运行中插件", "abiMajor": 1, "exeNames": ["TargetGame.exe"], "caps": [], "version": "1.0.0" }""");
        File.WriteAllText(Path.Combine(oldDir, "module.dll"), "old-dll");

        var pkgV2 = BuildPluginPackage("ext.acme.running", "1.1.0", "运行中插件", "new-dll");
        var entry = CreateEntry("ext.acme.running", pkgV2);

        // 模拟：发起下载时游戏未运行，但下载完成后提交前游戏已启动
        var gameRunning = false;
        var client = CreateClient(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("mirrors.json", StringComparison.Ordinal))
            {
                return JsonResponse(JsonSerializer.Serialize(new UpdateMirrorsManifest
                {
                    Mirrors = [new UpdateMirrorInfo { Id = "direct", Name = "GitHub", Prefix = string.Empty, Priority = 1 }],
                }));
            }

            gameRunning = true; // 下载过程中游戏被拉起
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pkgV2.ZipBytes) };
        }, _ => gameRunning);

        var result = await client.DownloadAndInstallAsync(entry, PluginsRoot, StagingRoot);

        Assert.False(result.Success);
        Assert.Equal(PluginMarketInstallFailure.Locked, result.Failure);
        Assert.Contains("正在运行", result.Message);
        Assert.Equal("old-dll", File.ReadAllText(Path.Combine(oldDir, "module.dll")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(StagingRoot));
    }

    [Fact]
    public void 状态比较_覆盖未安装_已安装_可更新_需要新版本Sparxie并透出本地可用性()
    {
        var pkg = BuildPluginPackage("ext.acme.status", "1.1.0", "状态插件");
        var remote = CreateEntry("ext.acme.status", pkg);

        // 未安装
        var notInstalled = PluginRegistryStatus.Compare(remote, (PluginEntry?)null);
        Assert.Equal(PluginMarketStatus.NotInstalled, notInstalled.Status);
        Assert.Null(notInstalled.LocalAvailability);

        // 本地 1.0.0（已启用）< 远端 1.1.0 → 可更新且透出 Ready
        var localOld = MakeLocalEntry("ext.acme.status", "1.0.0", PluginAvailability.Ready);
        var updateAvail = PluginRegistryStatus.Compare(remote, localOld);
        Assert.Equal(PluginMarketStatus.UpdateAvailable, updateAvail.Status);
        Assert.Equal(PluginAvailability.Ready, updateAvail.LocalAvailability);
        Assert.Equal("1.0.0", updateAvail.LocalVersion);

        // 本地 1.1.0（未启用）== 远端 1.1.0 → 已安装且透出 Untrusted
        var localSame = MakeLocalEntry("ext.acme.status", "1.1.0", PluginAvailability.Untrusted);
        var installed = PluginRegistryStatus.Compare(remote, localSame);
        Assert.Equal(PluginMarketStatus.Installed, installed.Status);
        Assert.Equal(PluginAvailability.Untrusted, installed.LocalAvailability);

        // 本地 1.2.0 > 远端 1.1.0 → 已安装（不误报可更新）
        var localNewer = MakeLocalEntry("ext.acme.status", "1.2.0", PluginAvailability.HashChanged);
        var newer = PluginRegistryStatus.Compare(remote, localNewer);
        Assert.Equal(PluginMarketStatus.Installed, newer.Status);
        Assert.Equal(PluginAvailability.HashChanged, newer.LocalAvailability);

        // 远端 ABI 过高 → RequiresNewerSparxie
        remote.AbiMajor = PluginManifest.SupportedAbiMajor + 1;
        var tooNew = PluginRegistryStatus.Compare(remote, localOld);
        Assert.Equal(PluginMarketStatus.RequiresNewerSparxie, tooNew.Status);
        Assert.Equal(PluginAvailability.Ready, tooNew.LocalAvailability);
    }

    private static readonly JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private PluginRegistryClient CreateClient(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        Func<IReadOnlyList<string>, bool>? isAnyProcessRunning = null)
    {
        var http = new HttpClient(new FakeHttpHandler(responder));
        var indexClient = new MultiSourceUpdateClient(
            http,
            new Dictionary<UpdateSourcePreference, string>
            {
                [UpdateSourcePreference.Website] = "https://site.test/plugins/v1/",
                [UpdateSourcePreference.JsDelivr] = "https://cdn.test/plugins/v1/",
                [UpdateSourcePreference.GitHub] = "https://raw.test/plugins/v1/",
            });
        var mirrorClient = new MultiSourceUpdateClient(
            http,
            new Dictionary<UpdateSourcePreference, string>
            {
                [UpdateSourcePreference.Website] = "https://site.test/update/v1/",
                [UpdateSourcePreference.JsDelivr] = "https://cdn.test/update/v1/",
                [UpdateSourcePreference.GitHub] = "https://raw.test/update/v1/",
            });
        return new PluginRegistryClient(_root, http, indexClient, mirrorClient, new PackageDownloader(http), isAnyProcessRunning: isAnyProcessRunning);
    }

    private static PluginRegistryEntry CreateEntry(string id, BuiltPackage pkg) => new()
    {
        Id = id,
        DisplayName = new LocalizedText { Zh = "测试插件", En = "Test Plugin" },
        Summary = new LocalizedText { Zh = "用于单测的插件", En = "Plugin for unit tests" },
        Author = "tester",
        Repo = $"https://github.com/acme/{id}",
        Homepage = $"https://github.com/acme/{id}",
        License = "MIT",
        AbiMajor = PluginManifest.SupportedAbiMajor,
        AbiMinor = 0,
        Caps = ["injects"],
        IconUrl = $"https://raw.githubusercontent.com/acme/{id}/main/icon.png",
        Latest = new PluginRegistryRelease
        {
            Version = pkg.Version,
            PublishedAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            ReleaseUrl = $"https://github.com/acme/{id}/releases/tag/v{pkg.Version}",
            DownloadUrl = $"https://github.com/acme/{id}/releases/download/v{pkg.Version}/{id}-{pkg.Version}.zip",
            SizeBytes = pkg.ZipBytes.Length,
            ZipSha256 = pkg.ZipSha256,
            DllSha256 = pkg.DllSha256,
            ManifestSha256 = pkg.ManifestSha256,
        },
    };

    private static PluginEntry MakeLocalEntry(string id, string version, PluginAvailability availability)
    {
        var manifestBytes = Encoding.UTF8.GetBytes(
            $$"""{ "id": "{{id}}", "displayName": "本地插件", "abiMajor": 1, "exeNames": ["Game.exe"], "caps": [], "version": "{{version}}" }""");
        Assert.True(PluginManifest.TryParse(manifestBytes, id, out var manifest, out _));
        return new PluginEntry(id, Path.Combine("C:\\plugins", id), availability, null, manifest, new string('1', 64), new string('2', 64), 100);
    }

    private sealed record BuiltPackage(string Version, byte[] ZipBytes, string ZipSha256, string DllSha256, string ManifestSha256);

    private static BuiltPackage BuildPluginPackage(string id, string version, string displayName, string dllContent = "mock-dll-payload")
    {
        var manifestBytes = Encoding.UTF8.GetBytes(
            $$"""{ "id": "{{id}}", "displayName": "{{displayName}}", "abiMajor": 1, "exeNames": ["SurelyNotRunning-99.exe"], "caps": ["injects"], "version": "{{version}}", "license": "MIT" }""");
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
}
