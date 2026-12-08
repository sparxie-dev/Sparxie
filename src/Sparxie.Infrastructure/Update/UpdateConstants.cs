namespace Sparxie.Infrastructure.Update;

public static class UpdateConstants
{
    public const string RepositorySlug = "sparxie-dev/Sparxie";
    public const string WebsiteMetadataBaseUrl = "https://sparxie.dev/update/v1/";
    public const string JsDelivrMetadataBaseUrl = $"https://cdn.jsdelivr.net/gh/{RepositorySlug}@metadata/v1/";
    public const string GitHubRawMetadataBaseUrl = $"https://raw.githubusercontent.com/{RepositorySlug}/metadata/v1/";
    public const string ReleasesBaseUrl = $"https://github.com/{RepositorySlug}/releases";

    public const string StableManifestFile = "stable.json";
    public const string PreviewManifestFile = "preview.json";
    public const string ChangelogsFile = "changelogs.json";
    public const string MirrorsFile = "mirrors.json";

    public static readonly TimeSpan MetadataRequestTimeout = TimeSpan.FromSeconds(5);

    /// <summary>远端 mirrors.json 不可达时的兜底镜像列表。</summary>
    public static IReadOnlyList<UpdateMirrorInfo> DefaultMirrors { get; } =
    [
        new() { Id = "gh-proxy", Name = "加速镜像 1", Prefix = "https://gh-proxy.com/", Priority = 1 },
        new() { Id = "ghfast", Name = "加速镜像 2", Prefix = "https://ghfast.top/", Priority = 2 },
        new() { Id = "github", Name = "GitHub", Prefix = string.Empty, Priority = 100 },
    ];
}
