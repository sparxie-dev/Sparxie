using System.Diagnostics;

namespace Sparxie.Infrastructure.Update;

/// <summary>
/// 目录级差分应用器抽象（便于离线单元测试与底层工具替换）。
/// </summary>
public interface IDiffPatcher
{
    bool IsAvailable { get; }

    Task ApplyDirectoryDiffAsync(
        string oldDirectory,
        string patchFilePath,
        string newDirectory,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 基于 sisong/HDiffPatch（hpatchz.exe）的目录级差分应用器。
/// </summary>
public sealed class HdiffPatcher : IDiffPatcher
{
    private readonly string _hpatchzPath;

    public HdiffPatcher(string? hpatchzPath = null)
    {
        _hpatchzPath = hpatchzPath ?? Path.Combine(AppContext.BaseDirectory, "hpatchz.exe");
    }

    public bool IsAvailable => File.Exists(_hpatchzPath);

    public async Task ApplyDirectoryDiffAsync(
        string oldDirectory,
        string patchFilePath,
        string newDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
        {
            throw new FileNotFoundException("未找到差分合成组件。", _hpatchzPath);
        }

        if (Directory.Exists(newDirectory))
        {
            Directory.Delete(newDirectory, recursive: true);
        }

        var psi = new ProcessStartInfo
        {
            FileName = _hpatchzPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(oldDirectory);
        psi.ArgumentList.Add(patchFilePath);
        psi.ArgumentList.Add(newDirectory);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动差分合成进程。");
        using var reg = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // ignore
            }
        });

        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        _ = await stdoutTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"差分合成失败（退出码 {process.ExitCode}）：{stderr.Trim()}");
        }
    }
}
