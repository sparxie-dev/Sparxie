using System.IO.Compression;
using Sparxie.Infrastructure.Configuration;

namespace Sparxie.Infrastructure.Update;

public sealed record UpdateEligibility(bool CanAutoUpdate, string? Reason);

/// <summary>
/// 原子更新执行器：优先目录级差分，缺失或异常时静默回退整包 ZIP；
/// 新版本先落盘到 staging 校验后再移动为 app-&lt;ver&gt; 并原子替换 version.ini。
/// </summary>
public sealed class AppUpdateApplier
{
    private const string DesktopExeName = "Sparxie.Desktop.exe";
    private const string ShellExeName = "Sparxie.exe";
    private const string VersionIniName = "version.ini";

    private readonly PackageDownloader _downloader;
    private readonly IDiffPatcher _diffPatcher;
    private readonly Action<string>? _log;

    public AppUpdateApplier(
        PackageDownloader downloader,
        IDiffPatcher? diffPatcher = null,
        Action<string>? log = null)
    {
        _downloader = downloader;
        _diffPatcher = diffPatcher ?? new HdiffPatcher();
        _log = log;
    }

    public static UpdateEligibility CheckEligibility(
        string dataRoot,
        string currentAppDirectory,
        string currentVersion,
        bool isWritable,
        UpdateManifest manifest)
    {
        if (!isWritable)
        {
            return new UpdateEligibility(false, "程序所在目录不可写，请以管理员身份运行或手动下载新版本覆盖。");
        }

        if (manifest.DisableAutoUpdate)
        {
            return new UpdateEligibility(false, "该版本不支持自动更新，请前往发布页面手动下载。");
        }

        if (!string.IsNullOrWhiteSpace(manifest.MinAutoUpdateVersion)
            && SemVer.TryParse(currentVersion, out var cur)
            && SemVer.TryParse(manifest.MinAutoUpdateVersion, out var minVer)
            && cur < minVer)
        {
            return new UpdateEligibility(false, $"当前版本过旧（需 ≥ {manifest.MinAutoUpdateVersion}），请手动下载新版本。");
        }

        var dirName = Path.GetFileName(currentAppDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!dirName.StartsWith("app-", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(Path.Combine(dataRoot, ShellExeName)))
        {
            return new UpdateEligibility(false, "当前不是标准发布目录结构，请前往发布页面手动下载更新。");
        }

        return new UpdateEligibility(true, null);
    }

    public async Task ApplyUpdateAsync(
        string dataRoot,
        string currentAppDirectory,
        string currentVersion,
        UpdateManifest manifest,
        IReadOnlyList<UpdateMirrorInfo> mirrors,
        UpdateSourcePreference sourcePreference,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!SemVer.TryParse(manifest.Version, out _))
        {
            throw new InvalidDataException($"更新清单版本号非法：{manifest.Version}");
        }

        var cacheDir = Path.Combine(dataRoot, "cache", "update");
        var stagingDir = Path.Combine(cacheDir, $"staging-{manifest.Version}");
        var targetAppDir = Path.Combine(dataRoot, $"app-{manifest.Version}");
        var normalizedTargetDir = NormalizeDirectoryPath(targetAppDir);
        var normalizedCurrentDir = NormalizeDirectoryPath(currentAppDirectory);
        if (string.Equals(
                normalizedTargetDir,
                normalizedCurrentDir,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidDataException($"目标更新目录与当前运行目录相同，拒绝原地覆盖：{manifest.Version}");
        }
        var versionIniPath = Path.Combine(dataRoot, VersionIniName);
        var versionIniBackupPath = Path.Combine(cacheDir, "version.ini.bak");
        string? extractedShellPath = null;

        Directory.CreateDirectory(cacheDir);
        TryDeleteDirectory(stagingDir);

        try
        {
            var patched = await TryApplyDiffAsync(
                currentAppDirectory, currentVersion, manifest, mirrors, sourcePreference, cacheDir, stagingDir, progress, cancellationToken)
                .ConfigureAwait(false);

            if (!patched)
            {
                var pkg = manifest.FullPackage;
                ValidateSafeFileName(pkg.FileName, nameof(pkg.FileName));
                var zipPath = Path.Combine(cacheDir, pkg.FileName);
                await _downloader.DownloadWithFailoverAsync(
                    pkg.Url, zipPath, pkg.Size, pkg.Sha256, mirrors, sourcePreference, progress, cancellationToken)
                    .ConfigureAwait(false);

                progress?.Report(new UpdateProgress(UpdateState.Applying, pkg.Size, pkg.Size, "正在准备新版本…"));
                extractedShellPath = ExtractFullPackageToStaging(zipPath, manifest.Version, cacheDir, stagingDir);
                EnsureDesktopExeExists(stagingDir);
            }

            if (File.Exists(versionIniPath))
            {
                File.Copy(versionIniPath, versionIniBackupPath, overwrite: true);
            }

            if (Directory.Exists(targetAppDir))
            {
                Directory.Delete(targetAppDir, recursive: true);
            }

            Directory.Move(stagingDir, targetAppDir);

            if (!string.IsNullOrEmpty(extractedShellPath)
                && !string.IsNullOrWhiteSpace(manifest.FullPackage.ShellSha256))
            {
                TryUpdateShellExecutable(dataRoot, extractedShellPath, manifest.FullPackage.ShellSha256);
            }

            AtomicFile.WriteAllTextAtomic(versionIniPath, $"exe_path=app-{manifest.Version}\\{DesktopExeName}\r\n");

            TryDeleteDirectory(cacheDir);
            progress?.Report(new UpdateProgress(UpdateState.ReadyToRestart, 100, 100, "更新已准备就绪，重启后生效。"));
        }
        catch
        {
            try
            {
                if (File.Exists(versionIniBackupPath))
                {
                    File.Copy(versionIniBackupPath, versionIniPath, overwrite: true);
                }
            }
            catch (Exception rollbackEx)
            {
                _log?.Invoke($"回滚 version.ini 失败：{rollbackEx.Message}");
            }

            TryDeleteDirectory(stagingDir);
            throw;
        }
    }

    public static void TryCleanupOldShellBackup(string dataRoot)
    {
        try
        {
            var oldShell = Path.Combine(dataRoot, ShellExeName + ".old");
            if (File.Exists(oldShell))
            {
                File.Delete(oldShell);
            }
        }
        catch
        {
            // 仍被占用则留待下次启动清理
        }
    }

    private async Task<bool> TryApplyDiffAsync(
        string currentAppDirectory,
        string currentVersion,
        UpdateManifest manifest,
        IReadOnlyList<UpdateMirrorInfo> mirrors,
        UpdateSourcePreference sourcePreference,
        string cacheDir,
        string stagingDir,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!_diffPatcher.IsAvailable || !TryFindMatchingDiff(currentVersion, manifest, out var diffInfo))
        {
            return false;
        }

        try
        {
            ValidateSafeFileName(diffInfo.FileName, nameof(diffInfo.FileName));
            _log?.Invoke($"命中差分更新：{currentVersion} -> {manifest.Version}");
            var patchFile = Path.Combine(cacheDir, diffInfo.FileName);
            await _downloader.DownloadWithFailoverAsync(
                diffInfo.Url, patchFile, diffInfo.Size, diffInfo.Sha256, mirrors, sourcePreference, progress, cancellationToken)
                .ConfigureAwait(false);

            progress?.Report(new UpdateProgress(UpdateState.Applying, diffInfo.Size, diffInfo.Size, "正在准备新版本…"));
            await _diffPatcher.ApplyDirectoryDiffAsync(currentAppDirectory, patchFile, stagingDir, cancellationToken)
                .ConfigureAwait(false);

            EnsureDesktopExeExists(stagingDir);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"差分更新失败，静默回退整包：{ex.Message}");
            TryDeleteDirectory(stagingDir);
            return false;
        }
    }

    private static bool TryFindMatchingDiff(string currentVersion, UpdateManifest manifest, out UpdateDiffInfo diff)
    {
        diff = null!;
        if (manifest.Diffs is not { Count: > 0 })
        {
            return false;
        }

        var key = SemVer.TryParse(currentVersion, out var parsed) ? parsed.ToString() : currentVersion;
        if ((manifest.Diffs.TryGetValue(currentVersion, out var found) || manifest.Diffs.TryGetValue(key, out found))
            && !string.IsNullOrWhiteSpace(found.Url))
        {
            diff = found;
            return true;
        }

        return false;
    }

    private static string? ExtractFullPackageToStaging(string zipPath, string newVersion, string cacheDir, string stagingDir)
    {
        var unpackDir = Path.Combine(cacheDir, $"unpack-{newVersion}");
        TryDeleteDirectory(unpackDir);
        Directory.CreateDirectory(unpackDir);

        try
        {
            ZipFile.ExtractToDirectory(zipPath, unpackDir, overwriteFiles: true);

            var foundAppDir = Directory.GetDirectories(unpackDir, "app-*", SearchOption.AllDirectories)
                .FirstOrDefault(d => File.Exists(Path.Combine(d, DesktopExeName)))
                ?? throw new InvalidDataException("更新包内未找到有效的程序目录。");

            Directory.Move(foundAppDir, stagingDir);

            var foundShell = Directory.GetFiles(unpackDir, ShellExeName, SearchOption.AllDirectories).FirstOrDefault();
            if (foundShell is null)
            {
                return null;
            }

            var copiedShell = Path.Combine(cacheDir, "Sparxie.new.exe");
            File.Copy(foundShell, copiedShell, overwrite: true);
            return copiedShell;
        }
        finally
        {
            TryDeleteDirectory(unpackDir);
        }
    }

    private static void EnsureDesktopExeExists(string stagingDir)
    {
        if (!File.Exists(Path.Combine(stagingDir, DesktopExeName)))
        {
            throw new InvalidDataException($"新版本目录缺少关键文件：{DesktopExeName}");
        }
    }

    private static string NormalizeDirectoryPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static void ValidateSafeFileName(string? fileName, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fileName)
            || fileName.Contains("..", StringComparison.Ordinal)
            || fileName.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0
            || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"更新清单文件名非法（{fieldName}）：{fileName}");
        }
    }

    private void TryUpdateShellExecutable(string dataRoot, string newShellPath, string expectedShellSha256)
    {
        try
        {
            var currentShell = Path.Combine(dataRoot, ShellExeName);
            if (File.Exists(currentShell)
                && string.Equals(PackageDownloader.ComputeSha256(currentShell), expectedShellSha256, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!string.Equals(PackageDownloader.ComputeSha256(newShellPath), expectedShellSha256, StringComparison.OrdinalIgnoreCase))
            {
                _log?.Invoke("新壳文件哈希不匹配，跳过壳更新。");
                return;
            }

            // Windows 允许重命名正在运行的 exe；旧壳留给下次启动时清理。
            var backupShell = currentShell + ".old";
            if (File.Exists(backupShell))
            {
                File.Delete(backupShell);
            }

            if (File.Exists(currentShell))
            {
                File.Move(currentShell, backupShell);
            }

            File.Copy(newShellPath, currentShell, overwrite: true);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"壳启动器更新跳过：{ex.Message}");
        }
    }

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
            // 清理失败不掩盖主流程
        }
    }
}
