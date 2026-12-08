using System.Text.Json.Serialization;

namespace Sparxie.Infrastructure.Update;

public enum UpdateChannel
{
    Stable,
    Preview,
}

public enum UpdateSourcePreference
{
    Auto,
    Website,
    JsDelivr,
    GitHub,
}

public enum UpdateState
{
    Idle,
    Checking,
    Available,
    Downloading,
    Verifying,
    Applying,
    ReadyToRestart,
    Error,
    NotSupported,
}

public sealed class UpdateManifest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("channel")]
    public string Channel { get; set; } = "stable";

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("published_at")]
    public DateTimeOffset PublishedAt { get; set; }

    [JsonPropertyName("min_auto_update_version")]
    public string? MinAutoUpdateVersion { get; set; }

    [JsonPropertyName("disable_auto_update")]
    public bool DisableAutoUpdate { get; set; }

    [JsonPropertyName("release_page")]
    public string ReleasePage { get; set; } = string.Empty;

    [JsonPropertyName("full_package")]
    public UpdatePackageInfo FullPackage { get; set; } = new();

    [JsonPropertyName("diffs")]
    public Dictionary<string, UpdateDiffInfo>? Diffs { get; set; }

    [JsonPropertyName("changelog")]
    public string Changelog { get; set; } = string.Empty;
}

public sealed class UpdatePackageInfo
{
    [JsonPropertyName("file_name")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("shell_sha256")]
    public string? ShellSha256 { get; set; }
}

public sealed class UpdateDiffInfo
{
    [JsonPropertyName("file_name")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;
}

public sealed class UpdateMirrorsManifest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("mirrors")]
    public List<UpdateMirrorInfo> Mirrors { get; set; } = [];
}

public sealed class UpdateMirrorInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// 镜像 URL 前缀，例如 "https://gh-proxy.com/"；空字符串表示直连原始 URL。
    /// </summary>
    [JsonPropertyName("prefix")]
    public string Prefix { get; set; } = string.Empty;

    [JsonPropertyName("priority")]
    public int Priority { get; set; } = 100;

    public string BuildUrl(string originalUrl)
    {
        if (string.IsNullOrWhiteSpace(Prefix))
        {
            return originalUrl;
        }

        return Prefix.EndsWith('/') ? Prefix + originalUrl : Prefix + "/" + originalUrl;
    }
}

public sealed class ChangelogsManifest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("entries")]
    public List<ChangelogEntry> Entries { get; set; } = [];
}

public sealed class ChangelogEntry
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("published_at")]
    public DateTimeOffset PublishedAt { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("body")]
    public string Body { get; set; } = string.Empty;
}

public sealed record UpdateProgress(
    UpdateState State,
    long DownloadedBytes,
    long TotalBytes,
    string? StatusText = null);

public sealed record UpdateCheckResult(
    UpdateManifest Manifest,
    IReadOnlyList<UpdateMirrorInfo> Mirrors,
    string MergedChangelogMarkdown,
    UpdateSourcePreference ResolvedMetadataSource,
    bool IsUpdateAvailable,
    bool IsIgnored);
