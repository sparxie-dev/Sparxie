using System.Globalization;
using Sparxie.Contracts.Models;
using Sparxie.Infrastructure.Update;

namespace Sparxie.Infrastructure.Plugins;

public sealed class LocalizedText
{
    public string Zh { get; set; } = string.Empty;

    public string En { get; set; } = string.Empty;

    public string Resolve(bool preferZh = true)
    {
        var zh = Zh?.Trim() ?? string.Empty;
        var en = En?.Trim() ?? string.Empty;
        return preferZh ? (zh.Length > 0 ? zh : en) : (en.Length > 0 ? en : zh);
    }
}

public sealed class PluginRegistryIndex
{
    public const int SupportedSchemaVersion = 1;

    public int SchemaVersion { get; set; } = SupportedSchemaVersion;

    public List<PluginRegistryEntry> Plugins { get; set; } = [];
}

public sealed class PluginRegistryEntry
{
    public string Id { get; set; } = string.Empty;

    public LocalizedText DisplayName { get; set; } = new();

    public LocalizedText Summary { get; set; } = new();

    public string Author { get; set; } = string.Empty;

    public string Repo { get; set; } = string.Empty;

    public string? Homepage { get; set; }

    public string License { get; set; } = string.Empty;

    public int AbiMajor { get; set; }

    public int AbiMinor { get; set; }

    public List<string> Caps { get; set; } = [];

    public string? IconUrl { get; set; }

    public LocalizedText? PrivacyNote { get; set; }

    public PluginRegistryRelease Latest { get; set; } = new();

    public string EffectiveHomepage => !string.IsNullOrWhiteSpace(Homepage) ? Homepage : Repo;

    public bool IsValid(out string error)
    {
        if (!GameIds.IsValidId(Id) || GameIds.TryGetBuiltIn(Id, out _))
        {
            error = $"插件标识非法：{Id}";
            return false;
        }

        if (DisplayName is null || string.IsNullOrWhiteSpace(DisplayName.Resolve()) || DisplayName.Zh?.Length > 64 || DisplayName.En?.Length > 64)
        {
            error = "displayName 为空或过长";
            return false;
        }

        if (Summary is null || string.IsNullOrWhiteSpace(Summary.Resolve()) || Summary.Zh?.Length > 300 || Summary.En?.Length > 300)
        {
            error = "summary 为空或过长";
            return false;
        }

        if (string.IsNullOrWhiteSpace(Author) || Author.Length > 64)
        {
            error = "author 为空或过长";
            return false;
        }

        if (string.IsNullOrWhiteSpace(License) || License.Length > 64)
        {
            error = "license 为空或过长";
            return false;
        }

        if (AbiMajor < 1 || AbiMinor < 0)
        {
            error = $"ABI 版本非法：{AbiMajor}.{AbiMinor}";
            return false;
        }

        if (PrivacyNote is not null && (PrivacyNote.Zh?.Length > 300 || PrivacyNote.En?.Length > 300))
        {
            error = "privacyNote 过长";
            return false;
        }

        if (!RemoteUrlPolicy.IsAllowed(Repo))
        {
            error = "repo 地址不合法";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(Homepage) && !RemoteUrlPolicy.IsAllowed(Homepage))
        {
            error = "homepage 地址不合法";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(IconUrl) && !RemoteUrlPolicy.IsAllowed(IconUrl))
        {
            error = "iconUrl 地址不合法";
            return false;
        }

        if (Latest is null)
        {
            error = "缺少 latest 发布信息";
            return false;
        }

        if (!SemVer.TryParse(Latest.Version, out _))
        {
            error = $"版本号不合法：{Latest.Version}";
            return false;
        }

        if (!RemoteUrlPolicy.IsAllowed(Latest.ReleaseUrl))
        {
            error = "releaseUrl 地址不合法";
            return false;
        }

        if (!RemoteUrlPolicy.IsAllowed(Latest.DownloadUrl))
        {
            error = "downloadUrl 地址不合法";
            return false;
        }

        if (Latest.SizeBytes is <= 0 or > PluginInstaller.MaxTotalBytes)
        {
            error = $"安装包大小超出允许范围：{Latest.SizeBytes}";
            return false;
        }

        if (!IsSha256Hex(Latest.ZipSha256) || !IsSha256Hex(Latest.DllSha256) || !IsSha256Hex(Latest.ManifestSha256))
        {
            error = "SHA-256 哈希格式不合法";
            return false;
        }

        error = string.Empty;
        return true;
    }

    internal static bool IsSha256Hex(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64)
        {
            return false;
        }

        foreach (var ch in value)
        {
            var hex = (ch is >= '0' and <= '9') || (ch is >= 'a' and <= 'f') || (ch is >= 'A' and <= 'F');
            if (!hex)
            {
                return false;
            }
        }

        return true;
    }
}

public sealed class PluginRegistryRelease
{
    public string Version { get; set; } = string.Empty;

    public DateTimeOffset PublishedAt { get; set; }

    public string ReleaseUrl { get; set; } = string.Empty;

    public string DownloadUrl { get; set; } = string.Empty;

    public long SizeBytes { get; set; }

    public string ZipSha256 { get; set; } = string.Empty;

    public string DllSha256 { get; set; } = string.Empty;

    public string ManifestSha256 { get; set; } = string.Empty;
}

public enum PluginMarketStatus
{
    NotInstalled,
    Installed,
    UpdateAvailable,
    RequiresNewerSparxie,
}

public sealed record PluginMarketState(
    PluginMarketStatus Status,
    PluginEntry? Local,
    PluginAvailability? LocalAvailability,
    string? LocalVersion);

public sealed record PluginRegistryFetchResult(
    PluginRegistryIndex Index,
    UpdateSourcePreference? Source,
    bool FromCache,
    string? Warning = null);

public enum PluginMarketInstallFailure
{
    None,
    InvalidEntry,
    AbiTooNew,
    AccessDenied,
    DownloadFailed,
    InspectFailed,
    VerificationMismatch,
    Locked,
    InstallFailed,
}

public sealed record PluginMarketInstallResult(
    bool Success,
    string Message,
    string? Id = null,
    bool Replaced = false,
    bool AlreadyUpToDate = false,
    PluginMarketInstallFailure Failure = PluginMarketInstallFailure.None);

public static class PluginRegistryStatus
{
    /// <summary>比较远端索引项与本地扫描到的插件，计算市场状态并透出本地可用性。</summary>
    public static PluginMarketState Compare(PluginRegistryEntry remote, PluginEntry? local)
    {
        var localVersion = local?.Manifest?.Version;
        if (remote.AbiMajor > PluginManifest.SupportedAbiMajor)
        {
            return new PluginMarketState(PluginMarketStatus.RequiresNewerSparxie, local, local?.Availability, localVersion);
        }

        if (local is null)
        {
            return new PluginMarketState(PluginMarketStatus.NotInstalled, null, null, null);
        }

        if (SemVer.TryParse(localVersion, out var installedVer)
            && SemVer.TryParse(remote.Latest.Version, out var remoteVer)
            && remoteVer > installedVer)
        {
            return new PluginMarketState(PluginMarketStatus.UpdateAvailable, local, local.Availability, localVersion);
        }

        return new PluginMarketState(PluginMarketStatus.Installed, local, local.Availability, localVersion);
    }

    public static PluginMarketState Compare(PluginRegistryEntry remote, IReadOnlyList<PluginEntry> localEntries) =>
        Compare(remote, localEntries.FirstOrDefault(item => string.Equals(item.Id, remote.Id, StringComparison.Ordinal)));

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024L => $"{(bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture)} MB",
        >= 1024L => $"{(bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture)} KB",
        _ => $"{bytes} B",
    };
}
