using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Sparxie.Contracts.Models;
using Sparxie.Desktop.Services;
using Sparxie.Desktop.ViewModels;
using Sparxie.Infrastructure.Plugins;
using Sparxie.Infrastructure.Processes;

namespace Desktop.Tests;

[Collection("GameDirectory")]
public sealed class GameBackgroundServiceTests : IDisposable
{
    private const string PluginId = "ext.acme.bgtest";
    private static readonly byte[] ValidPngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0, 0];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sparxie-bg-tests-" + Guid.NewGuid().ToString("N"));
    private readonly Func<IReadOnlyList<GameDescriptor>> _originalPluginSource = GameDirectory.PluginSource;

    public GameBackgroundServiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        GameDirectory.PluginSource = () => [];
        GameDirectory.Reload();
        GameDirectory.PluginSource = _originalPluginSource;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string CacheDir => Path.Combine(_dir, "backgrounds");

    private static HttpResponseMessage OkBytes(byte[] bytes, string mediaType = "image/png", Uri? finalUri = null)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        if (finalUri is not null)
        {
            response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, finalUri);
        }

        return response;
    }

    private static HttpResponseMessage OkJson(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpClient FakeClient(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
        new(new StubHandler(responder));

    [Fact]
    public void 空缓存返回空列表_损坏列表与丢失图片文件安全过滤()
    {
        var service = new GameBackgroundService(FakeClient(_ => throw new HttpRequestException("offline")), CacheDir);

        Assert.Empty(service.GetCachedBackgrounds(GameType.Genshin));
        Assert.Null(service.GetCachedBackgroundPath(GameType.Genshin));
        Assert.Null(service.GetSelectedId(GameType.Genshin));

        Directory.CreateDirectory(CacheDir);
        File.WriteAllText(Path.Combine(CacheDir, "hk4e_cn.list"), "{ invalid json");
        Assert.Empty(service.GetCachedBackgrounds(GameType.Genshin));

        var existingImg = Path.Combine(CacheDir, "hk4e_cn-ok.img");
        File.WriteAllBytes(existingImg, ValidPngBytes);
        File.WriteAllText(Path.Combine(CacheDir, "hk4e_cn.list"), """
            [
              { "Id": "gone", "ImageFile": "hk4e_cn-missing.img", "VideoUrl": null, "ThemeFile": null },
              { "Id": "keep", "ImageFile": "hk4e_cn-ok.img", "VideoUrl": null, "ThemeFile": "missing-theme.img" }
            ]
            """);

        var cached = service.GetCachedBackgrounds(GameType.Genshin);
        var item = Assert.Single(cached);
        Assert.Equal("keep", item.Id);
        Assert.Equal(existingImg, item.ImagePath);
        Assert.Null(item.ThemePath);
    }

    [Fact]
    public async Task 官方背景联网拉取落盘_后续命中本地缓存且离线回退旧缓存()
    {
        var hits = new List<string>();
        const string bgUrl1 = "https://cdn.example.com/gs-bg-1.png";
        const string bgUrl2 = "https://cdn.example.com/gs-bg-2.png";
        const string themeUrl = "https://cdn.example.com/gs-theme-1.png";
        const string videoUrl = "https://cdn.example.com/gs-bg-1.mp4";
        const string iconUrl = "https://cdn.example.com/gs-icon.png";

        var online = new GameBackgroundService(FakeClient(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            hits.Add(url);
            if (url.Contains("getAllGameBasicInfo", StringComparison.Ordinal))
            {
                return OkJson($$"""
                    { "data": { "game_info_list": [ {
                      "game": { "biz": "hk4e_cn" },
                      "backgrounds": [
                        { "id": "bg-1", "background": { "url": "{{bgUrl1}}" }, "video": { "url": "{{videoUrl}}" }, "theme": { "url": "{{themeUrl}}" } },
                        { "id": "bg-2", "background": { "url": "{{bgUrl2}}" } }
                      ]
                    } ] } }
                    """);
            }

            if (url.Contains("getGames", StringComparison.Ordinal))
            {
                return OkJson($$"""
                    { "data": { "games": [ {
                      "biz": "hk4e_cn",
                      "display": { "icon": { "url": "{{iconUrl}}" } }
                    } ] } }
                    """);
            }

            return OkBytes(ValidPngBytes);
        }), CacheDir);

        var fetched = await online.GetBackgroundsAsync(GameType.Genshin);
        Assert.Equal(2, fetched.Count);
        Assert.True(File.Exists(fetched[0].ImagePath));
        Assert.NotNull(fetched[0].ThemePath);
        Assert.True(File.Exists(fetched[0].ThemePath!));
        Assert.True(fetched[0].HasVideo);

        // 选择第二张后持久化，同步缓存路径直接命中第二张
        online.SetSelectedId(GameType.Genshin, "bg-2");
        Assert.Equal("bg-2", online.GetSelectedId(GameType.Genshin));
        Assert.Equal(fetched[1].ImagePath, online.GetCachedBackgroundPath(GameType.Genshin));

        // 动态背景视频按需落盘且不留 .part 暂存，再次请求直接命中本地缓存不再走网络
        var videoPath = await online.EnsureVideoAsync(fetched[0]);
        Assert.NotNull(videoPath);
        Assert.True(File.Exists(videoPath!));
        Assert.False(File.Exists(videoPath + ".part"));

        var hitsBeforeCacheCheck = hits.Count;
        Assert.Equal(videoPath, await online.EnsureVideoAsync(fetched[0]));
        Assert.Equal(2, (await online.GetBackgroundsAsync(GameType.Genshin)).Count);
        Assert.Equal(hitsBeforeCacheCheck, hits.Count);

        // 图标同样支持缓存与离线回退
        var iconPath = await online.GetGameIconPathAsync(GameType.Genshin);
        Assert.NotNull(iconPath);
        Assert.True(File.Exists(iconPath!));

        // 离线实例（新建实例无内存备忘，所有网络请求均抛错）必须回退到磁盘缓存
        var offline = new GameBackgroundService(FakeClient(_ => throw new HttpRequestException("offline")), CacheDir);
        var fallback = await offline.GetBackgroundsAsync(GameType.Genshin);
        Assert.Equal(2, fallback.Count);
        Assert.Equal(fetched.Select(i => i.ImagePath), fallback.Select(i => i.ImagePath));
        Assert.Equal(iconPath, await offline.GetGameIconPathAsync(GameType.Genshin));
    }

    [Fact]
    public async Task 插件远程背景拒绝超限下载_非图片与内网跳转_合法图片缓存且支持离线回退()
    {
        const string tooBigHeaderUrl = "https://cdn.example.com/header-too-big.png";
        const string tooBigStreamUrl = "https://cdn.example.com/stream-too-big.png";
        const string notImageUrl = "https://cdn.example.com/page.html";
        const string ssrfRedirectUrl = "https://cdn.example.com/redirect.png";
        const string goodUrl = "https://cdn.example.com/valid.png";
        const string apiUrl = "https://api.example.com/bg";

        GameDirectory.PluginSource = () =>
        [
            new GameDescriptor(
                PluginId,
                "背景测试插件",
                ["BgTest.exe"],
                BackgroundApi: new BackgroundApiSpec { Url = apiUrl, Path = "list", ItemPath = "u" }),
        ];
        GameDirectory.Reload();

        var service = new GameBackgroundService(FakeClient(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url == apiUrl)
            {
                return OkJson($$"""
                    { "list": [
                      { "u": "{{tooBigHeaderUrl}}" },
                      { "u": "{{tooBigStreamUrl}}" },
                      { "u": "{{notImageUrl}}" },
                      { "u": "{{ssrfRedirectUrl}}" },
                      { "u": "{{goodUrl}}" }
                    ] }
                    """);
            }

            if (url == tooBigHeaderUrl)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new HeaderOnlyTooLargeContent(9 * 1024 * 1024),
                    RequestMessage = req,
                };
                return response;
            }

            if (url == tooBigStreamUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ChunkedOversizeContent(8 * 1024 * 1024 + 4096),
                    RequestMessage = req,
                };
            }

            if (url == notImageUrl)
            {
                var res = OkBytes(Encoding.UTF8.GetBytes("<html>not an image</html>"), "text/html");
                res.RequestMessage = req;
                return res;
            }

            if (url == ssrfRedirectUrl)
            {
                return OkBytes(ValidPngBytes, finalUri: new Uri("https://127.0.0.1/internal.png"));
            }

            var ok = OkBytes(ValidPngBytes);
            ok.RequestMessage = req;
            return ok;
        }), CacheDir);

        var items = await service.GetBackgroundsAsync(new GameKey(PluginId));
        var only = Assert.Single(items);
        Assert.True(File.Exists(only.ImagePath));

        // 离线后依然命中已缓存的合法图片
        var offline = new GameBackgroundService(FakeClient(_ => throw new HttpRequestException("offline")), CacheDir);
        var cached = await offline.GetBackgroundsAsync(new GameKey(PluginId));
        Assert.Equal(only.ImagePath, Assert.Single(cached).ImagePath);

        // API 响应超过 MaxApiBytes（256 KB）被拒绝时，保留旧缓存不被清空
        var oversizeApi = new GameBackgroundService(FakeClient(_ =>
            OkJson($$"""{ "list": [ { "u": "{{goodUrl}}" } ], "pad": "{{new string('x', RemoteUrlPolicy.MaxApiBytes + 1024)}}" }""")), CacheDir);
        var retained = await oversizeApi.GetBackgroundsAsync(new GameKey(PluginId));
        Assert.Equal(only.ImagePath, Assert.Single(retained).ImagePath);
    }

    [Fact]
    public async Task 主页构造期同步呈现缓存背景_离线刷新不清空且支持切换与暂停回归()
    {
        // 回归 MainWindow 启动背景缓存问题：HomeViewModel 构造期先同步读取磁盘缓存并设置 BackgroundPath/BackgroundThemePath，
        // 早于窗口订阅 PropertyChanged；后续后台拉取若离线失败，也不得把已显示的缓存背景清空。
        Directory.CreateDirectory(CacheDir);
        var img1 = Path.Combine(CacheDir, "hk4e_cn-1.img");
        var img2 = Path.Combine(CacheDir, "hk4e_cn-2.img");
        var theme1 = Path.Combine(CacheDir, "hk4e_cn-theme.img");
        File.WriteAllBytes(img1, ValidPngBytes);
        File.WriteAllBytes(img2, ValidPngBytes);
        File.WriteAllBytes(theme1, ValidPngBytes);
        File.WriteAllText(Path.Combine(CacheDir, "hk4e_cn.list"), """
            [
              { "Id": "b1", "ImageFile": "hk4e_cn-1.img", "VideoUrl": "https://cdn.example.com/b1.mp4", "ThemeFile": "hk4e_cn-theme.img" },
              { "Id": "b2", "ImageFile": "hk4e_cn-2.img", "VideoUrl": null, "ThemeFile": null }
            ]
            """);
        File.WriteAllText(Path.Combine(CacheDir, "hk4e_cn.sel"), "b1");

        var data = new DesktopDataService(Path.Combine(_dir, "config.json"));
        data.Load();
        var requestReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offline = new GameBackgroundService(FakeClient(_ =>
        {
            requestReached.TrySetResult();
            throw new HttpRequestException("offline");
        }), CacheDir);

        var home = new HomeViewModel(data, new LauncherService(), offline);

        // 构造一结束即同步有值（早于任何外部 PropertyChanged 订阅）
        Assert.Equal(img1, home.BackgroundPath);
        Assert.Equal(theme1, home.BackgroundThemePath);
        Assert.Equal(2, home.BackgroundDots.Count);
        Assert.True(home.HasMultipleBackgrounds);
        Assert.True(home.HasBackgroundVideo);
        Assert.True(home.ShowBackgroundControls);
        Assert.Equal(1.0, home.PauseButtonOpacity);

        // 等待后台异步刷新跑完（离线回退缓存），已显示的背景不得被清空
        await requestReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Yield();
        Assert.Equal(img1, home.BackgroundPath);
        Assert.Equal(theme1, home.BackgroundThemePath);

        // 切换背景与暂停开关
        home.SelectBackgroundCommand.Execute(1);
        Assert.Equal(img2, home.BackgroundPath);
        Assert.Null(home.BackgroundThemePath);
        Assert.False(home.HasBackgroundVideo);
        Assert.Equal("b2", offline.GetSelectedId(GameType.Genshin));

        Assert.False(home.IsBackgroundPaused);
        home.ToggleBackgroundPauseCommand.Execute(null);
        Assert.True(home.IsBackgroundPaused);
        Assert.Equal("播放动态背景", home.PauseAutomationName);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = responder(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    private sealed class HeaderOnlyTooLargeContent : HttpContent
    {
        private readonly long _length;

        public HeaderOnlyTooLargeContent(long length)
        {
            _length = length;
            Headers.ContentLength = length;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("Content-Length 已超上限，不应读取响应流");

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }

    private sealed class ChunkedOversizeContent(long totalBytes) : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new RepeatingZeroStream(totalBytes));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }

        private sealed class RepeatingZeroStream(long totalBytes) : Stream
        {
            private long _read;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => _read; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
            public override int Read(Span<byte> buffer)
            {
                var remaining = totalBytes - _read;
                if (remaining <= 0)
                {
                    return 0;
                }

                var n = (int)Math.Min(buffer.Length, remaining);
                buffer[..n].Clear();
                if (_read == 0 && n >= ValidPngBytes.Length)
                {
                    ValidPngBytes.CopyTo(buffer);
                }

                _read += n;
                return n;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
