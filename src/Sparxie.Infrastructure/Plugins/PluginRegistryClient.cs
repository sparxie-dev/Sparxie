using System.Text.Json;
using System.Text.Json.Serialization;
using Sparxie.Infrastructure.Configuration;
using Sparxie.Infrastructure.Processes;
using Sparxie.Infrastructure.Update;

namespace Sparxie.Infrastructure.Plugins;

/// <summary>
/// 社区插件索引客户端：复用多源元数据故障转移与镜像下载器，拉取索引、缓存离线副本，
/// 并在下载安装时强制执行 zip / module.dll / plugin.json SHA-256 与标识/版本交叉校验。
/// 下载安装只落盘到 plugins\&lt;id&gt;\，绝不写入 plugin-trust.json（不自动启用）。
/// </summary>
public sealed class PluginRegistryClient
{
    public const string WebsiteBaseUrl = "https://sparxie.dev/plugins/v1/";
    public const string JsDelivrBaseUrl = "https://cdn.jsdelivr.net/gh/sparxie-dev/plugin-registry@main/v1/";
    public const string GitHubRawBaseUrl = "https://raw.githubusercontent.com/sparxie-dev/plugin-registry/main/v1/";
    public const string IndexFileName = "index.json";

    public static IReadOnlyDictionary<UpdateSourcePreference, string> DefaultBaseUrls { get; } =
        new Dictionary<UpdateSourcePreference, string>
        {
            [UpdateSourcePreference.Website] = WebsiteBaseUrl,
            [UpdateSourcePreference.JsDelivr] = JsDelivrBaseUrl,
            [UpdateSourcePreference.GitHub] = GitHubRawBaseUrl,
        };

    private static readonly JsonSerializerOptions CacheJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    private readonly string _dataRoot;
    private readonly MultiSourceUpdateClient _indexClient;
    private readonly MultiSourceUpdateClient _mirrorClient;
    private readonly PackageDownloader _downloader;
    private readonly Func<IReadOnlyList<string>, bool> _isAnyProcessRunning;
    private readonly Action<string>? _log;

    public PluginRegistryClient(
        string dataRoot,
        HttpClient? httpClient = null,
        MultiSourceUpdateClient? indexClient = null,
        MultiSourceUpdateClient? mirrorClient = null,
        PackageDownloader? downloader = null,
        Action<string>? log = null,
        Func<IReadOnlyList<string>, bool>? isAnyProcessRunning = null)
    {
        _dataRoot = dataRoot;
        var sharedHttp = httpClient ?? (indexClient is null || mirrorClient is null || downloader is null
            ? MultiSourceUpdateClient.CreateDefaultHttpClient()
            : null);
        _indexClient = indexClient ?? new MultiSourceUpdateClient(sharedHttp, DefaultBaseUrls);
        _mirrorClient = mirrorClient ?? new MultiSourceUpdateClient(sharedHttp);
        _downloader = downloader ?? new PackageDownloader(sharedHttp, log);
        _isAnyProcessRunning = isAnyProcessRunning ?? GameProcessDetector.IsAnyRunning;
        _log = log;
    }

    public string CacheFilePath => Path.Combine(_dataRoot, "cache", "plugins", IndexFileName);

    /// <summary>同步读取本地缓存的插件索引；不存在或损坏时返回 null。</summary>
    public PluginRegistryIndex? TryLoadCachedIndex()
    {
        try
        {
            if (!File.Exists(CacheFilePath))
            {
                return null;
            }

            var raw = JsonSerializer.Deserialize<PluginRegistryIndex>(File.ReadAllBytes(CacheFilePath), CacheJsonOptions);
            return raw is { SchemaVersion: PluginRegistryIndex.SupportedSchemaVersion }
                ? SanitizeIndex(raw)
                : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>从三源拉取插件索引并更新缓存；所有远端源不可达且本地有缓存时回退到缓存。</summary>
    public async Task<PluginRegistryFetchResult> FetchIndexAsync(
        UpdateSourcePreference sourcePreference = UpdateSourcePreference.Auto,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var (raw, source) = await _indexClient.FetchJsonWithFailoverAsync<PluginRegistryIndex>(
                IndexFileName, sourcePreference, cancellationToken).ConfigureAwait(false);

            if (raw.SchemaVersion != PluginRegistryIndex.SupportedSchemaVersion)
            {
                throw new InvalidDataException($"不支持的插件索引版本：{raw.SchemaVersion}，请更新 Sparxie。");
            }

            var index = SanitizeIndex(raw);
            TrySaveCache(index);
            return new PluginRegistryFetchResult(index, source, FromCache: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"拉取插件索引失败，尝试读取本地缓存：{ex.Message}");
            if (TryLoadCachedIndex() is { } cached)
            {
                return new PluginRegistryFetchResult(cached, null, FromCache: true, Warning: "当前无法连接插件索引，正在显示已缓存列表。");
            }

            throw;
        }
    }

    /// <summary>
    /// 下载插件压缩包到暂存目录，完成 zip SHA-256、解包检查、以及 id / version / module.dll / plugin.json 交叉校验后再提交。
    /// 任一校验不通过立即中止并清理暂存目录；提交成功后插件保持未启用（或需重新确认）状态。
    /// </summary>
    public async Task<PluginMarketInstallResult> DownloadAndInstallAsync(
        PluginRegistryEntry entry,
        string pluginsRoot,
        string stagingRoot,
        UpdateSourcePreference sourcePreference = UpdateSourcePreference.Auto,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!entry.IsValid(out var validationError))
        {
            return new PluginMarketInstallResult(false, $"索引条目不合法：{validationError}", entry.Id, Failure: PluginMarketInstallFailure.InvalidEntry);
        }

        if (entry.AbiMajor > PluginManifest.SupportedAbiMajor)
        {
            return new PluginMarketInstallResult(
                false,
                $"该插件需要更新版本的 Sparxie（需要 ABI {entry.AbiMajor}，当前支持 {PluginManifest.SupportedAbiMajor}）。",
                entry.Id,
                Failure: PluginMarketInstallFailure.AbiTooNew);
        }

        if (IsInstalledPluginRunning(pluginsRoot, entry.Id))
        {
            return new PluginMarketInstallResult(
                false,
                "该插件对应的游戏正在运行，请先退出游戏再更新。",
                entry.Id,
                Failure: PluginMarketInstallFailure.Locked);
        }

        var downloadDir = Path.Combine(stagingRoot, "market-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(downloadDir);
        }
        catch (UnauthorizedAccessException)
        {
            return new PluginMarketInstallResult(
                false,
                $"没有权限写入暂存目录：{stagingRoot}。请以管理员身份运行 Sparxie 后重试。",
                entry.Id,
                Failure: PluginMarketInstallFailure.AccessDenied);
        }
        catch (IOException ex)
        {
            return new PluginMarketInstallResult(false, $"无法准备暂存目录：{ex.Message}", entry.Id, Failure: PluginMarketInstallFailure.InstallFailed);
        }

        PluginInspection? inspection = null;
        try
        {
            var mirrors = await _mirrorClient.FetchMirrorsAsync(sourcePreference, cancellationToken).ConfigureAwait(false);
            var zipPath = Path.Combine(downloadDir, $"{entry.Id}-{entry.Latest.Version}.zip");

            try
            {
                await _downloader.DownloadWithFailoverAsync(
                    entry.Latest.DownloadUrl,
                    zipPath,
                    entry.Latest.SizeBytes,
                    entry.Latest.ZipSha256,
                    mirrors,
                    sourcePreference,
                    progress,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"下载插件 {entry.Id} 失败：{ex.Message}");
                return new PluginMarketInstallResult(false, $"下载失败：{SummarizeError(ex)}", entry.Id, Failure: PluginMarketInstallFailure.DownloadFailed);
            }

            progress?.Report(new UpdateProgress(UpdateState.Verifying, entry.Latest.SizeBytes, entry.Latest.SizeBytes, "正在解包并交叉校验…"));

            inspection = PluginInstaller.Inspect(zipPath, pluginsRoot, stagingRoot);
            if (!inspection.Success || inspection.PluginRoot is null)
            {
                return new PluginMarketInstallResult(false, inspection.Message, entry.Id, Failure: PluginMarketInstallFailure.InspectFailed);
            }

            if (VerifyExtracted(inspection, entry) is { } mismatch)
            {
                return new PluginMarketInstallResult(false, mismatch, entry.Id, Failure: PluginMarketInstallFailure.VerificationMismatch);
            }

            if (inspection.Kind == PluginInstallKind.Identical)
            {
                return new PluginMarketInstallResult(true, "已安装相同版本，没有改动。", entry.Id, Replaced: false, AlreadyUpToDate: true);
            }

            // 下载耗时期间用户可能启动了游戏：提交替换前二次核验运行状态，命中则中止并清理暂存。
            if (inspection.Kind != PluginInstallKind.New && IsInstalledPluginRunning(pluginsRoot, entry.Id))
            {
                return new PluginMarketInstallResult(
                    false,
                    "该插件对应的游戏正在运行，请先退出游戏再更新。",
                    entry.Id,
                    Failure: PluginMarketInstallFailure.Locked);
            }

            progress?.Report(new UpdateProgress(UpdateState.Applying, entry.Latest.SizeBytes, entry.Latest.SizeBytes, "正在安装到插件目录…"));

            var committed = PluginInstaller.Commit(inspection, pluginsRoot, stagingRoot);
            inspection = null; // Commit 已负责清理暂存目录
            if (!committed.Success)
            {
                var failure = committed.Failure switch
                {
                    PluginInstallFailure.AccessDenied => PluginMarketInstallFailure.AccessDenied,
                    PluginInstallFailure.Locked => PluginMarketInstallFailure.Locked,
                    _ => PluginMarketInstallFailure.InstallFailed,
                };
                return new PluginMarketInstallResult(false, committed.Message, entry.Id, Failure: failure);
            }

            return new PluginMarketInstallResult(
                true,
                committed.Replaced ? "已更新，请重新确认并启用。" : "已安装，请查看并启用。",
                committed.Id,
                committed.Replaced);
        }
        finally
        {
            if (inspection is not null)
            {
                PluginInstaller.Discard(inspection);
            }

            TryDeleteDirectory(downloadDir);
        }
    }

    private bool IsInstalledPluginRunning(string pluginsRoot, string id)
    {
        var manifestPath = Path.Combine(pluginsRoot, id, PluginCatalog.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return false;
        }

        try
        {
            var bytes = File.ReadAllBytes(manifestPath);
            return PluginManifest.TryParse(bytes, id, out var manifest, out _)
                && _isAnyProcessRunning(manifest.ExeNames);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? VerifyExtracted(PluginInspection inspection, PluginRegistryEntry entry)
    {
        if (!string.Equals(inspection.Id, entry.Id, StringComparison.Ordinal))
        {
            return $"安全校验失败：压缩包内插件标识（{inspection.Id}）与索引（{entry.Id}）不一致，已中止安装。";
        }

        if (!string.Equals(inspection.Version?.Trim(), entry.Latest.Version.Trim(), StringComparison.Ordinal))
        {
            return $"安全校验失败：压缩包内版本（{inspection.Version ?? "未声明"}）与索引（{entry.Latest.Version}）不一致，已中止安装。";
        }

        var dllPath = Path.Combine(inspection.PluginRoot!, PluginManifest.ModuleFileName);
        var manifestPath = Path.Combine(inspection.PluginRoot!, PluginCatalog.ManifestFileName);

        var actualDllSha = PackageDownloader.ComputeSha256(dllPath);
        if (!string.Equals(actualDllSha, entry.Latest.DllSha256, StringComparison.OrdinalIgnoreCase))
        {
            return "安全校验失败：module.dll 哈希与索引不一致，已中止安装。";
        }

        var actualManifestSha = PackageDownloader.ComputeSha256(manifestPath);
        if (!string.Equals(actualManifestSha, entry.Latest.ManifestSha256, StringComparison.OrdinalIgnoreCase))
        {
            return "安全校验失败：plugin.json 哈希与索引不一致，已中止安装。";
        }

        return null;
    }

    private static PluginRegistryIndex SanitizeIndex(PluginRegistryIndex raw)
    {
        var valid = new List<PluginRegistryEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in raw.Plugins ?? [])
        {
            if (item is not null && item.IsValid(out _) && seen.Add(item.Id))
            {
                item.Caps ??= [];
                valid.Add(item);
            }
        }

        return new PluginRegistryIndex
        {
            SchemaVersion = raw.SchemaVersion,
            Plugins = valid,
        };
    }

    private void TrySaveCache(PluginRegistryIndex index)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CacheFilePath)!);
            AtomicFile.WriteAllTextAtomic(CacheFilePath, JsonSerializer.Serialize(index, CacheJsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"写入插件索引缓存失败：{ex.Message}");
        }
    }

    private static string SummarizeError(Exception ex) => ex switch
    {
        AggregateException agg when agg.InnerExceptions.Count > 0 => agg.InnerExceptions[0].Message,
        _ => ex.Message,
    };

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // 暂存清理失败不掩盖主流程结果
        }
    }
}
