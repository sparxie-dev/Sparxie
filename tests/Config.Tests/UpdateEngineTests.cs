using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sparxie.Infrastructure.Update;
using Xunit;

namespace Config.Tests;

public sealed class UpdateEngineTests
{
    [Fact]
    public void SemVer_解析与比较符合规范()
    {
        Assert.True(SemVer.TryParse("v0.2.1+abc123", out var v021));
        Assert.True(SemVer.TryParse("0.2.2-preview.1", out var v022Preview1));
        Assert.True(SemVer.TryParse("0.2.2-preview.2", out var v022Preview2));
        Assert.True(SemVer.TryParse("0.2.2", out var v022));

        Assert.True(v021 < v022Preview1);
        Assert.True(v022Preview1 < v022Preview2);
        Assert.True(v022Preview2 < v022);
        Assert.Equal("0.2.1", v021.ToString());
        Assert.Equal("0.2.2-preview.1", v022Preview1.ToString());
    }

    [Fact]
    public async Task MultiSourceUpdateClient_主源失败自动切备源并合并多版本日志()
    {
        var manifestJson = JsonSerializer.Serialize(new UpdateManifest
        {
            Version = "0.2.3",
            Channel = "stable",
            ReleasePage = "https://github.com/sparxie-dev/Sparxie/releases/tag/v0.2.3",
            Changelog = "fallback changelog",
            FullPackage = new UpdatePackageInfo
            {
                FileName = "Sparxie-desktop-0.2.3-win-x64.zip",
                Url = "https://github.com/sparxie-dev/Sparxie/releases/download/v0.2.3/Sparxie-desktop-0.2.3-win-x64.zip",
                Size = 100,
                Sha256 = "abc",
            },
        });
        var changelogsJson = JsonSerializer.Serialize(new ChangelogsManifest
        {
            Entries =
            [
                new ChangelogEntry { Version = "0.2.3", Title = "v0.2.3", Body = "- 新增自动更新" },
                new ChangelogEntry { Version = "0.2.2", Title = "v0.2.2", Body = "- 修复触屏问题" },
                new ChangelogEntry { Version = "0.2.1", Title = "v0.2.1", Body = "- 旧版本不应出现" },
            ],
        });
        var mirrorsJson = JsonSerializer.Serialize(new UpdateMirrorsManifest
        {
            Mirrors =
            [
                new UpdateMirrorInfo { Id = "m1", Name = "镜像 1", Prefix = "https://mirror.test/", Priority = 1 },
            ],
        });

        var requestedUrls = new List<string>();
        var handler = new FakeHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            requestedUrls.Add(url);
            if (url.StartsWith("https://site.test/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }

            if (url.EndsWith("stable.json", StringComparison.Ordinal))
            {
                return JsonResponse(manifestJson);
            }

            if (url.EndsWith("changelogs.json", StringComparison.Ordinal))
            {
                return JsonResponse(changelogsJson);
            }

            if (url.EndsWith("mirrors.json", StringComparison.Ordinal))
            {
                return JsonResponse(mirrorsJson);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new MultiSourceUpdateClient(
            new HttpClient(handler),
            new Dictionary<UpdateSourcePreference, string>
            {
                [UpdateSourcePreference.Website] = "https://site.test/v1/",
                [UpdateSourcePreference.JsDelivr] = "https://cdn.test/v1/",
                [UpdateSourcePreference.GitHub] = "https://raw.test/v1/",
            });

        var result = await client.CheckForUpdateAsync(
            currentVersion: "0.2.1",
            channel: UpdateChannel.Stable,
            sourcePreference: UpdateSourcePreference.Auto,
            ignoredVersion: null,
            respectIgnore: true);

        Assert.True(result.IsUpdateAvailable);
        Assert.Equal(UpdateSourcePreference.JsDelivr, result.ResolvedMetadataSource);
        Assert.Single(result.Mirrors);
        Assert.Contains("新增自动更新", result.MergedChangelogMarkdown);
        Assert.Contains("修复触屏问题", result.MergedChangelogMarkdown);
        Assert.DoesNotContain("旧版本不应出现", result.MergedChangelogMarkdown);

        // 验证忽略版本在自动检查时生效，手动检查时不拦截
        var ignoredAuto = await client.CheckForUpdateAsync("0.2.1", UpdateChannel.Stable, UpdateSourcePreference.Auto, "0.2.3", respectIgnore: true);
        Assert.False(ignoredAuto.IsUpdateAvailable);
        Assert.True(ignoredAuto.IsIgnored);

        var manual = await client.CheckForUpdateAsync("0.2.1", UpdateChannel.Stable, UpdateSourcePreference.Auto, "0.2.3", respectIgnore: false);
        Assert.True(manual.IsUpdateAvailable);
        Assert.False(manual.IsIgnored);
    }

    [Fact]
    public async Task PackageDownloader_支持断点续传且校验失败时自动切换镜像源()
    {
        var tempDir = CreateTempDir();
        try
        {
            var expectedBytes = Encoding.UTF8.GetBytes("Sparxie valid release payload 1234567890");
            var expectedHash = Convert.ToHexStringLower(SHA256.HashData(expectedBytes));
            var corruptedBytes = Encoding.UTF8.GetBytes("CORRUPTED payload from bad mirror!!!");

            var destPath = Path.Combine(tempDir, "pkg.zip");
            // 预先写入前 10 字节模拟断点续传
            await File.WriteAllBytesAsync(destPath + ".part", expectedBytes[..10]);

            var sawRangeHeader = false;
            var handler = new FakeHttpHandler(req =>
            {
                var url = req.RequestUri!.ToString();
                if (url.StartsWith("https://bad-mirror.test/", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(corruptedBytes),
                    };
                }

                if (req.Headers.Range?.Ranges.FirstOrDefault() is { From: long from } && from > 0)
                {
                    sawRangeHeader = true;
                    var slice = expectedBytes[(int)from..];
                    var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(slice),
                    };
                    resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, expectedBytes.Length - 1, expectedBytes.Length);
                    return resp;
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(expectedBytes),
                };
            });

            var downloader = new PackageDownloader(new HttpClient(handler));
            var mirrors = new List<UpdateMirrorInfo>
            {
                new() { Id = "bad", Name = "坏镜像", Prefix = "https://bad-mirror.test/", Priority = 1 },
                new() { Id = "good", Name = "GitHub", Prefix = string.Empty, Priority = 2 },
            };

            var file = await downloader.DownloadWithFailoverAsync(
                "https://github.com/sparxie-dev/Sparxie/releases/download/v0.2.2/pkg.zip",
                destPath,
                expectedBytes.Length,
                expectedHash,
                mirrors,
                UpdateSourcePreference.Auto);

            Assert.Equal(destPath, file);
            Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(destPath));
            // 坏镜像返回 200 覆盖并删掉坏 .part，随后好镜像完整下载成功
            Assert.False(sawRangeHeader);

            // 单独验证好镜像的 Range 断点续传
            var resumePath = Path.Combine(tempDir, "resume.zip");
            await File.WriteAllBytesAsync(resumePath + ".part", expectedBytes[..10]);
            await downloader.DownloadWithFailoverAsync(
                "https://github.com/sparxie-dev/Sparxie/releases/download/v0.2.2/resume.zip",
                resumePath,
                expectedBytes.Length,
                expectedHash,
                [new UpdateMirrorInfo { Id = "good", Name = "GitHub", Prefix = string.Empty, Priority = 1 }],
                UpdateSourcePreference.GitHub);

            Assert.True(sawRangeHeader);
            Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(resumePath));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task AppUpdateApplier_差分成功直接原子更新version_ini()
    {
        var root = CreateTempDir();
        try
        {
            var oldApp = Path.Combine(root, "app-0.2.1");
            Directory.CreateDirectory(oldApp);
            await File.WriteAllTextAsync(Path.Combine(oldApp, "Sparxie.Desktop.exe"), "old");
            await File.WriteAllTextAsync(Path.Combine(root, "Sparxie.exe"), "shell-v1");
            await File.WriteAllTextAsync(Path.Combine(root, "version.ini"), "exe_path=app-0.2.1\\Sparxie.Desktop.exe\r\n");

            var patchBytes = Encoding.UTF8.GetBytes("fake-hdiff-bytes");
            var patchHash = Convert.ToHexStringLower(SHA256.HashData(patchBytes));

            var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(patchBytes),
            });

            var patcher = new FakeDiffPatcher(shouldSucceed: true);
            var applier = new AppUpdateApplier(new PackageDownloader(new HttpClient(handler)), patcher);
            var manifest = new UpdateManifest
            {
                Version = "0.2.2",
                FullPackage = new UpdatePackageInfo
                {
                    FileName = "Sparxie-desktop-0.2.2-win-x64.zip",
                    Url = "https://github.com/sparxie-dev/Sparxie/releases/download/v0.2.2/full.zip",
                    Size = 100,
                    Sha256 = "unused",
                },
                Diffs = new Dictionary<string, UpdateDiffInfo>
                {
                    ["0.2.1"] = new UpdateDiffInfo
                    {
                        FileName = "Sparxie-diff-0.2.1-to-0.2.2-win-x64.hdiff",
                        Url = "https://github.com/sparxie-dev/Sparxie/releases/download/v0.2.2/diff.hdiff",
                        Size = patchBytes.Length,
                        Sha256 = patchHash,
                    },
                },
            };

            await applier.ApplyUpdateAsync(
                root,
                oldApp,
                "0.2.1",
                manifest,
                [new UpdateMirrorInfo { Id = "gh", Name = "GitHub", Prefix = string.Empty, Priority = 1 }],
                UpdateSourcePreference.Auto);

            Assert.True(patcher.Called);
            Assert.True(File.Exists(Path.Combine(root, "app-0.2.2", "Sparxie.Desktop.exe")));
            Assert.Equal("exe_path=app-0.2.2\\Sparxie.Desktop.exe\r\n", await File.ReadAllTextAsync(Path.Combine(root, "version.ini")));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public async Task AppUpdateApplier_差分失败静默回退整包并安全更新壳文件()
    {
        var root = CreateTempDir();
        try
        {
            var oldApp = Path.Combine(root, "app-0.2.1");
            Directory.CreateDirectory(oldApp);
            await File.WriteAllTextAsync(Path.Combine(oldApp, "Sparxie.Desktop.exe"), "old");
            await File.WriteAllTextAsync(Path.Combine(root, "Sparxie.exe"), "shell-v1");
            await File.WriteAllTextAsync(Path.Combine(root, "version.ini"), "exe_path=app-0.2.1\\Sparxie.Desktop.exe\r\n");

            var newShellBytes = Encoding.UTF8.GetBytes("shell-v2-updated");
            var newShellHash = Convert.ToHexStringLower(SHA256.HashData(newShellBytes));
            var zipBytes = CreateFakeReleaseZip("0.2.2", newShellBytes);
            var zipHash = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
            var patchBytes = Encoding.UTF8.GetBytes("patch-that-will-fail");
            var patchHash = Convert.ToHexStringLower(SHA256.HashData(patchBytes));

            var handler = new FakeHttpHandler(req =>
            {
                var url = req.RequestUri!.ToString();
                var data = url.EndsWith(".hdiff", StringComparison.Ordinal) ? patchBytes : zipBytes;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(data),
                };
            });

            var patcher = new FakeDiffPatcher(shouldSucceed: false);
            var applier = new AppUpdateApplier(new PackageDownloader(new HttpClient(handler)), patcher);
            var manifest = new UpdateManifest
            {
                Version = "0.2.2",
                FullPackage = new UpdatePackageInfo
                {
                    FileName = "Sparxie-desktop-0.2.2-win-x64.zip",
                    Url = "https://github.com/sparxie-dev/Sparxie/releases/download/v0.2.2/full.zip",
                    Size = zipBytes.Length,
                    Sha256 = zipHash,
                    ShellSha256 = newShellHash,
                },
                Diffs = new Dictionary<string, UpdateDiffInfo>
                {
                    ["0.2.1"] = new UpdateDiffInfo
                    {
                        FileName = "diff.hdiff",
                        Url = "https://github.com/sparxie-dev/Sparxie/releases/download/v0.2.2/diff.hdiff",
                        Size = patchBytes.Length,
                        Sha256 = patchHash,
                    },
                },
            };

            await applier.ApplyUpdateAsync(
                root,
                oldApp,
                "0.2.1",
                manifest,
                [new UpdateMirrorInfo { Id = "gh", Name = "GitHub", Prefix = string.Empty, Priority = 1 }],
                UpdateSourcePreference.Auto);

            Assert.True(patcher.Called);
            Assert.True(File.Exists(Path.Combine(root, "app-0.2.2", "Sparxie.Desktop.exe")));
            Assert.Equal("exe_path=app-0.2.2\\Sparxie.Desktop.exe\r\n", await File.ReadAllTextAsync(Path.Combine(root, "version.ini")));
            Assert.Equal(newShellBytes, await File.ReadAllBytesAsync(Path.Combine(root, "Sparxie.exe")));
            Assert.True(File.Exists(Path.Combine(root, "Sparxie.exe.old")));

            AppUpdateApplier.TryCleanupOldShellBackup(root);
            Assert.False(File.Exists(Path.Combine(root, "Sparxie.exe.old")));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public async Task AppUpdateApplier_拒绝非法版本号_原地覆盖与路径穿越文件名()
    {
        var root = CreateTempDir();
        try
        {
            var oldApp = Path.Combine(root, "app-0.2.1");
            Directory.CreateDirectory(oldApp);
            await File.WriteAllTextAsync(Path.Combine(oldApp, "Sparxie.Desktop.exe"), "old");

            var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([]),
            });
            var applier = new AppUpdateApplier(new PackageDownloader(new HttpClient(handler)), new FakeDiffPatcher(shouldSucceed: true));
            var mirrors = new[] { new UpdateMirrorInfo { Id = "gh", Name = "GitHub", Prefix = string.Empty, Priority = 1 } };

            // 1. 非法版本号
            var badVersionManifest = new UpdateManifest
            {
                Version = "../0.2.2",
                FullPackage = new UpdatePackageInfo { FileName = "pkg.zip", Url = "https://example.test/pkg.zip", Size = 1, Sha256 = "abc" },
            };
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                applier.ApplyUpdateAsync(root, oldApp, "0.2.1", badVersionManifest, mirrors, UpdateSourcePreference.Auto));

            // 2. 目标目录与当前目录相同（原地覆盖）
            var sameDirManifest = new UpdateManifest
            {
                Version = "0.2.1",
                FullPackage = new UpdatePackageInfo { FileName = "pkg.zip", Url = "https://example.test/pkg.zip", Size = 1, Sha256 = "abc" },
            };
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                applier.ApplyUpdateAsync(root, oldApp, "0.2.1", sameDirManifest, mirrors, UpdateSourcePreference.Auto));

            // 3. FullPackage.FileName 含路径穿越
            var badFullNameManifest = new UpdateManifest
            {
                Version = "0.2.2",
                FullPackage = new UpdatePackageInfo { FileName = "..\\evil.zip", Url = "https://example.test/pkg.zip", Size = 1, Sha256 = "abc" },
            };
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                applier.ApplyUpdateAsync(root, oldApp, "0.2.1", badFullNameManifest, mirrors, UpdateSourcePreference.Auto));

            // 4. Diff.FileName 含路径穿越时差分阶段被拦截并回退，若整包也非法则抛出 InvalidDataException
            var badDiffAndFullManifest = new UpdateManifest
            {
                Version = "0.2.2",
                FullPackage = new UpdatePackageInfo { FileName = "sub/pkg.zip", Url = "https://example.test/pkg.zip", Size = 1, Sha256 = "abc" },
                Diffs = new Dictionary<string, UpdateDiffInfo>
                {
                    ["0.2.1"] = new UpdateDiffInfo
                    {
                        FileName = "../evil.hdiff",
                        Url = "https://example.test/diff.hdiff",
                        Size = 1,
                        Sha256 = "abc",
                    },
                },
            };
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                applier.ApplyUpdateAsync(root, oldApp, "0.2.1", badDiffAndFullManifest, mirrors, UpdateSourcePreference.Auto));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void MarkdownToHtmlConverter_正确转义并拦截危险链接()
    {
        var html = MarkdownToHtmlConverter.ConvertToHtmlDocument("""
            ## 更新内容
            - 支持 **多源** 与 `SHA-256`
            - [官网](https://sparxie.dev) 与 [恶意](javascript:alert(1))
            - <script>alert(1)</script>
            """);

        Assert.Contains("<h2>更新内容</h2>", html);
        Assert.Contains("<strong>多源</strong>", html);
        Assert.Contains("<code>SHA-256</code>", html);
        Assert.Contains("<a href=\"https://sparxie.dev\">官网</a>", html);
        Assert.DoesNotContain("javascript:alert", html);
        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
    }

    private static byte[] CreateFakeReleaseZip(string version, byte[] shellBytes)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var desktopEntry = zip.CreateEntry($"Sparxie/app-{version}/Sparxie.Desktop.exe");
            using (var s = desktopEntry.Open())
            {
                s.Write(Encoding.UTF8.GetBytes($"desktop-{version}"));
            }

            var shellEntry = zip.CreateEntry("Sparxie/Sparxie.exe");
            using (var s = shellEntry.Open())
            {
                s.Write(shellBytes);
            }
        }

        return ms.ToArray();
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sparxie-update-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class FakeDiffPatcher(bool shouldSucceed) : IDiffPatcher
    {
        public bool IsAvailable => true;
        public bool Called { get; private set; }

        public async Task ApplyDirectoryDiffAsync(string oldDirectory, string patchFilePath, string newDirectory, CancellationToken cancellationToken = default)
        {
            Called = true;
            if (!shouldSucceed)
            {
                throw new InvalidOperationException("模拟差分失败");
            }

            Directory.CreateDirectory(newDirectory);
            await File.WriteAllTextAsync(Path.Combine(newDirectory, "Sparxie.Desktop.exe"), "patched-new", cancellationToken);
        }
    }
}
