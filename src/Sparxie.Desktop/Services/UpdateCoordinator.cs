using System.Diagnostics;
using System.Reflection;
using Sparxie.Infrastructure.Update;

namespace Sparxie.Desktop.Services;

/// <summary>
/// 桌面端更新协调器：衔接配置、多源元数据检查、静默启动检查、弹窗生命周期与重启流程。
/// </summary>
public sealed class UpdateCoordinator
{
    private readonly DesktopDataService _data;
    private readonly MultiSourceUpdateClient _client;
    private readonly AppUpdateApplier _applier;
    private readonly Func<bool> _hasActiveGame;
    private int _checking;

    public UpdateCoordinator(
        DesktopDataService data,
        Func<bool>? hasActiveGame = null,
        MultiSourceUpdateClient? client = null,
        AppUpdateApplier? applier = null)
    {
        _data = data;
        _hasActiveGame = hasActiveGame ?? (() => false);
        _client = client ?? new MultiSourceUpdateClient();
        _applier = applier ?? new AppUpdateApplier(
            new PackageDownloader(log: msg => DesktopLog.Write(msg)),
            log: msg => DesktopLog.Write(msg));

        // 清理上次更新壳文件留下的 Sparxie.exe.old
        AppUpdateApplier.TryCleanupOldShellBackup(AppPaths.DataRoot);
    }

    public string CurrentVersion { get; } =
        typeof(UpdateCoordinator).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion?.Split('+')[0] ?? "0.0.0";

    public bool HasActiveGameSession => _hasActiveGame();

    public UpdateChannel CurrentChannel =>
        Enum.TryParse<UpdateChannel>(_data.Preferences.UpdateChannel, ignoreCase: true, out var channel)
            ? channel
            : UpdateChannel.Stable;

    public UpdateSourcePreference CurrentSource =>
        Enum.TryParse<UpdateSourcePreference>(_data.Preferences.UpdateSource, ignoreCase: true, out var source)
            ? source
            : UpdateSourcePreference.Auto;

    public bool AutoCheckUpdate
    {
        get => _data.Preferences.AutoCheckUpdate;
        set
        {
            _data.Preferences.AutoCheckUpdate = value;
            SavePreferencesQuietly();
        }
    }

    public bool AutoRestartAfterUpdate
    {
        get => _data.Preferences.AutoRestartAfterUpdate;
        set
        {
            _data.Preferences.AutoRestartAfterUpdate = value;
            SavePreferencesQuietly();
        }
    }

    public void SetChannel(UpdateChannel channel)
    {
        _data.Preferences.UpdateChannel = channel.ToString();
        SavePreferencesQuietly();
    }

    public void SetSource(UpdateSourcePreference source)
    {
        _data.Preferences.UpdateSource = source.ToString();
        SavePreferencesQuietly();
    }

    public void IgnoreVersion(string version)
    {
        _data.Preferences.IgnoredUpdateVersion = version;
        SavePreferencesQuietly();
    }

    public void ClearIgnoredVersion()
    {
        if (_data.Preferences.IgnoredUpdateVersion is null)
        {
            return;
        }

        _data.Preferences.IgnoredUpdateVersion = null;
        SavePreferencesQuietly();
    }

    public async Task<UpdateCheckResult?> CheckForUpdateAsync(bool isManual, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1)
        {
            return null;
        }

        try
        {
            var result = await _client.CheckForUpdateAsync(
                currentVersion: CurrentVersion,
                channel: CurrentChannel,
                sourcePreference: CurrentSource,
                ignoredVersion: _data.Preferences.IgnoredUpdateVersion,
                respectIgnore: !isManual,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            DesktopLog.Write($"检查更新完成：当前={CurrentVersion}，最新={result.Manifest.Version}，可用={result.IsUpdateAvailable}，源={result.ResolvedMetadataSource}");
            return result;
        }
        finally
        {
            Interlocked.Exchange(ref _checking, 0);
        }
    }

    public UpdateEligibility CheckEligibility(UpdateManifest manifest) =>
        AppUpdateApplier.CheckEligibility(
            AppPaths.DataRoot,
            AppContext.BaseDirectory,
            CurrentVersion,
            AppPaths.IsWritable,
            manifest);

    public Task ApplyUpdateAsync(
        UpdateManifest manifest,
        IReadOnlyList<UpdateMirrorInfo> mirrors,
        UpdateSourcePreference sourcePreference,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken) =>
        _applier.ApplyUpdateAsync(
            AppPaths.DataRoot,
            AppContext.BaseDirectory,
            CurrentVersion,
            manifest,
            mirrors,
            sourcePreference,
            progress,
            cancellationToken);

    /// <summary>释放单实例互斥体，拉起根目录 Sparxie.exe 并退出当前进程。</summary>
    public bool TryRestartViaShell(out string? error)
    {
        try
        {
            var shellExe = Path.Combine(AppPaths.DataRoot, "Sparxie.exe");
            if (!File.Exists(shellExe))
            {
                error = "未找到根目录启动器（Sparxie.exe），请手动重新启动 Sparxie。";
                return false;
            }

            App.ReleaseSingleInstance();
            Process.Start(new ProcessStartInfo
            {
                FileName = shellExe,
                WorkingDirectory = AppPaths.DataRoot,
                UseShellExecute = true,
            });
            Environment.Exit(0);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            DesktopLog.Write("更新后重启失败", ex);
            error = $"重启失败：{ex.Message}";
            return false;
        }
    }

    private void SavePreferencesQuietly()
    {
        try
        {
            _data.SavePreferences();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DesktopLog.Write("保存更新偏好失败", ex);
        }
    }
}
