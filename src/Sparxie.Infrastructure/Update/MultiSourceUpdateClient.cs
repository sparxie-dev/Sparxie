using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Sparxie.Infrastructure.Update;

/// <summary>多源元数据客户端：按 官网 -> jsDelivr -> GitHub Raw 顺序拉取清单，单源超时自动故障转移。</summary>
public sealed class MultiSourceUpdateClient
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _httpClient;
    private readonly IReadOnlyDictionary<UpdateSourcePreference, string> _baseUrls;
    private readonly TimeSpan _perSourceTimeout;
    private UpdateSourcePreference? _lastWorkingSource;

    public MultiSourceUpdateClient(
        HttpClient? httpClient = null,
        IReadOnlyDictionary<UpdateSourcePreference, string>? baseUrls = null,
        TimeSpan? perSourceTimeout = null)
    {
        _httpClient = httpClient ?? CreateDefaultHttpClient();
        _baseUrls = baseUrls ?? new Dictionary<UpdateSourcePreference, string>
        {
            [UpdateSourcePreference.Website] = UpdateConstants.WebsiteMetadataBaseUrl,
            [UpdateSourcePreference.JsDelivr] = UpdateConstants.JsDelivrMetadataBaseUrl,
            [UpdateSourcePreference.GitHub] = UpdateConstants.GitHubRawMetadataBaseUrl,
        };
        _perSourceTimeout = perSourceTimeout ?? UpdateConstants.MetadataRequestTimeout;
    }

    public static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Sparxie-Updater/1.0");
        return client;
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(
        string currentVersion,
        UpdateChannel channel,
        UpdateSourcePreference sourcePreference,
        string? ignoredVersion,
        bool respectIgnore,
        CancellationToken cancellationToken = default)
    {
        var manifestFile = channel == UpdateChannel.Preview
            ? UpdateConstants.PreviewManifestFile
            : UpdateConstants.StableManifestFile;

        var (manifest, resolvedSource) = await FetchJsonWithFailoverAsync<UpdateManifest>(
            manifestFile, sourcePreference, cancellationToken).ConfigureAwait(false);

        var mirrors = await FetchMirrorsAsync(resolvedSource, cancellationToken).ConfigureAwait(false);

        var changelogs = await TryFetchOptionalAsync<ChangelogsManifest>(
            UpdateConstants.ChangelogsFile, resolvedSource, cancellationToken).ConfigureAwait(false);

        var isNewer = IsNewerVersion(currentVersion, manifest.Version);
        var isIgnored = isNewer
            && respectIgnore
            && !string.IsNullOrWhiteSpace(ignoredVersion)
            && IsVersionAtOrBelow(manifest.Version, ignoredVersion);

        return new UpdateCheckResult(
            manifest,
            mirrors,
            BuildMergedChangelog(currentVersion, manifest, changelogs),
            resolvedSource,
            IsUpdateAvailable: isNewer && !isIgnored,
            IsIgnored: isIgnored);
    }

    /// <summary>拉取镜像加速列表（mirrors.json），不可达时回退 <see cref="UpdateConstants.DefaultMirrors"/>。</summary>
    public async Task<IReadOnlyList<UpdateMirrorInfo>> FetchMirrorsAsync(
        UpdateSourcePreference sourcePreference = UpdateSourcePreference.Auto,
        CancellationToken cancellationToken = default)
    {
        var mirrors = (await TryFetchOptionalAsync<UpdateMirrorsManifest>(
            UpdateConstants.MirrorsFile, sourcePreference, cancellationToken).ConfigureAwait(false))?.Mirrors;
        return mirrors is { Count: > 0 }
            ? mirrors.OrderBy(m => m.Priority).ToList()
            : UpdateConstants.DefaultMirrors;
    }

    public static bool IsNewerVersion(string currentVersion, string candidateVersion) =>
        SemVer.TryParse(currentVersion, out var current)
        && SemVer.TryParse(candidateVersion, out var candidate)
        && candidate > current;

    public static bool IsVersionAtOrBelow(string candidateVersion, string targetVersion) =>
        SemVer.TryParse(candidateVersion, out var candidate)
        && SemVer.TryParse(targetVersion, out var target)
        && candidate <= target;

    public static string BuildMergedChangelog(
        string currentVersion,
        UpdateManifest targetManifest,
        ChangelogsManifest? changelogs)
    {
        if (changelogs is { Entries.Count: > 0 }
            && SemVer.TryParse(currentVersion, out var curVer)
            && SemVer.TryParse(targetManifest.Version, out var targetVer))
        {
            var matched = changelogs.Entries
                .Where(e => SemVer.TryParse(e.Version, out var v)
                    && v > curVer
                    && v <= targetVer
                    && (targetVer.IsPrerelease || (!e.Prerelease && !v.IsPrerelease)))
                .Take(10)
                .ToList();

            if (matched.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (var entry in matched)
                {
                    var heading = string.IsNullOrWhiteSpace(entry.Title) ? $"v{entry.Version}" : entry.Title;
                    sb.Append("## ").AppendLine(heading).AppendLine();
                    if (!string.IsNullOrWhiteSpace(entry.Body))
                    {
                        sb.AppendLine(entry.Body.Trim());
                    }

                    sb.AppendLine().AppendLine("---").AppendLine();
                }

                return sb.ToString().TrimEnd('-', '\r', '\n', ' ');
            }
        }

        return !string.IsNullOrWhiteSpace(targetManifest.Changelog)
            ? targetManifest.Changelog.Trim()
            : $"## v{targetManifest.Version}\n\n暂无详细更新日志，请前往发布页面查看。";
    }

    private async Task<T?> TryFetchOptionalAsync<T>(
        string fileName,
        UpdateSourcePreference source,
        CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            var (data, _) = await FetchJsonWithFailoverAsync<T>(fileName, source, cancellationToken).ConfigureAwait(false);
            return data;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private IReadOnlyList<UpdateSourcePreference> ResolveOrder(UpdateSourcePreference preference)
    {
        if (preference != UpdateSourcePreference.Auto)
        {
            return [preference];
        }

        var order = new List<UpdateSourcePreference>(3);
        if (_lastWorkingSource is { } last && _baseUrls.ContainsKey(last))
        {
            order.Add(last);
        }

        foreach (var candidate in new[] { UpdateSourcePreference.Website, UpdateSourcePreference.JsDelivr, UpdateSourcePreference.GitHub })
        {
            if (_baseUrls.ContainsKey(candidate) && !order.Contains(candidate))
            {
                order.Add(candidate);
            }
        }

        return order;
    }

    /// <summary>按优先级顺序向配置的多源拉取 JSON，单源超时或失败时自动故障转移。</summary>
    public async Task<(T Data, UpdateSourcePreference Source)> FetchJsonWithFailoverAsync<T>(
        string fileName,
        UpdateSourcePreference preference = UpdateSourcePreference.Auto,
        CancellationToken cancellationToken = default)
        where T : class
    {
        List<Exception>? errors = null;

        foreach (var source in ResolveOrder(preference))
        {
            if (!_baseUrls.TryGetValue(source, out var baseUrl))
            {
                continue;
            }

            var url = baseUrl.EndsWith('/') ? baseUrl + fileName : baseUrl + "/" + fileName;
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(_perSourceTimeout);

            try
            {
                using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var data = await response.Content.ReadFromJsonAsync<T>(JsonOptions, linkedCts.Token).ConfigureAwait(false)
                    ?? throw new InvalidDataException($"元数据为空：{url}");

                _lastWorkingSource = source;
                return (data, source);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors ??= [];
                errors.Add(new InvalidOperationException($"更新源 {source} 失败：{ex.Message}", ex));
            }
        }

        throw errors is { Count: 1 }
            ? errors[0]
            : new AggregateException("所有更新源均不可用，请检查网络连接或稍后重试。", errors ?? []);
    }
}
