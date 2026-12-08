using Microsoft.Win32;

namespace Sparxie.Desktop.Services;

/// <summary>HKCU 注册表读写抽象，便于单测验证协议注册逻辑而不触碰真实注册表。</summary>
public interface IUrlProtocolStore
{
    string? ReadString(string subKey, string valueName);

    void WriteString(string subKey, string valueName, string value);

    void DeleteTree(string subKey);
}

public sealed class CurrentUserUrlProtocolStore : IUrlProtocolStore
{
    public string? ReadString(string subKey, string valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKey, writable: false);
        return key?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    public void WriteString(string subKey, string valueName, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(subKey, writable: true);
        key.SetValue(valueName, value, RegistryValueKind.String);
    }

    public void DeleteTree(string subKey) =>
        Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
}

/// <summary>
/// 在 HKCU\Software\Classes\sparxie 注册/注销自定义 URL 协议（无需管理员权限）。
/// 便携发布布局下优先指向根目录壳程序 Sparxie.exe，这样自动更新替换 app-* 目录后协议仍持续有效；
/// 便携目录整体移动后，启动时会自动刷新注册表中的路径。
/// </summary>
public sealed class UrlProtocolRegistrar
{
    public const string RootSubKey = @"Software\Classes\sparxie";
    public const string IconSubKey = @"Software\Classes\sparxie\DefaultIcon";
    public const string CommandSubKey = @"Software\Classes\sparxie\shell\open\command";
    public const string ProtocolDescription = "URL:Sparxie Protocol";
    public const string UrlProtocolValueName = "URL Protocol";

    private readonly IUrlProtocolStore _store;
    private readonly Func<string?> _executablePathProvider;

    public UrlProtocolRegistrar(
        IUrlProtocolStore? store = null,
        Func<string?>? executablePathProvider = null)
    {
        _store = store ?? new CurrentUserUrlProtocolStore();
        _executablePathProvider = executablePathProvider ?? (() => ResolveExecutablePath(AppPaths.DataRoot, Environment.ProcessPath));
    }

    /// <summary>有根目录 Sparxie.exe 壳时优先用它（可跨版本更新保持稳定），否则退回当前进程路径。</summary>
    public static string? ResolveExecutablePath(string dataRoot, string? processPath, Func<string, bool>? fileExists = null)
    {
        var exists = fileExists ?? File.Exists;
        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            var shellExe = Path.Combine(dataRoot, "Sparxie.exe");
            if (exists(shellExe))
            {
                return shellExe;
            }
        }

        return string.IsNullOrWhiteSpace(processPath) ? null : processPath;
    }

    public static string FormatCommand(string executablePath)
    {
        var normalized = ValidateExecutablePath(executablePath);
        return $"\"{normalized}\" \"%1\"";
    }

    public static string FormatDefaultIcon(string executablePath)
    {
        var normalized = ValidateExecutablePath(executablePath);
        return $"\"{normalized}\",0";
    }

    public string? GetRegisteredCommand() => _store.ReadString(CommandSubKey, string.Empty);

    public bool IsRegisteredForCurrentExecutable()
    {
        var exePath = _executablePathProvider();
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        var expectedCommand = FormatCommand(exePath);
        var expectedIcon = FormatDefaultIcon(exePath);
        return _store.ReadString(RootSubKey, UrlProtocolValueName) is not null
            && string.Equals(_store.ReadString(CommandSubKey, string.Empty), expectedCommand, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_store.ReadString(IconSubKey, string.Empty), expectedIcon, StringComparison.OrdinalIgnoreCase);
    }

    public void Register()
    {
        var exePath = _executablePathProvider();
        if (string.IsNullOrWhiteSpace(exePath))
        {
            throw new InvalidOperationException("无法确定当前 Sparxie 可执行文件路径");
        }

        var command = FormatCommand(exePath);
        var icon = FormatDefaultIcon(exePath);
        _store.WriteString(RootSubKey, string.Empty, ProtocolDescription);
        _store.WriteString(RootSubKey, UrlProtocolValueName, string.Empty);
        _store.WriteString(IconSubKey, string.Empty, icon);
        _store.WriteString(CommandSubKey, string.Empty, command);
    }

    public void Unregister() => _store.DeleteTree(RootSubKey);

    /// <summary>启用协议时在启动期检查注册表路径：若便携目录已移动或注册项缺失，则静默刷新并返回 true。</summary>
    public bool EnsureCurrentIfEnabled(bool enabled)
    {
        if (!enabled || IsRegisteredForCurrentExecutable())
        {
            return false;
        }

        Register();
        return true;
    }

    private static string ValidateExecutablePath(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("可执行文件路径不能为空", nameof(executablePath));
        }

        var trimmed = executablePath.Trim();
        if (trimmed.Any(c => char.IsControl(c) || c == '"'))
        {
            throw new ArgumentException("可执行文件路径包含非法字符", nameof(executablePath));
        }

        return trimmed;
    }
}
