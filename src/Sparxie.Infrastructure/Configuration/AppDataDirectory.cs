using System.Diagnostics.CodeAnalysis;

namespace Sparxie.Infrastructure.Configuration;

/// <summary>
/// 用户数据根目录（config.json / logs / cache）。
/// 发布包采用 app 目录式布局：根目录是壳启动器 Sparxie.exe，程序本体在 app-&lt;版本&gt;\ 里，
/// 旧版本目录会被壳清理，所以数据必须放在 app-* 的上一级；直接从任意目录运行（开发/旧布局）时仍取程序所在目录。
/// </summary>
public static class AppDataDirectory
{
    private const string AppDirectoryPrefix = "app-";
    private static string? _override;

    /// <summary>测试/调试场景覆写数据根目录（如 --data-dir）；传 null 或空白时恢复默认解析。</summary>
    public static void SetOverride(string? directory)
    {
        _override = string.IsNullOrWhiteSpace(directory)
            ? null
            : Path.GetFullPath(directory.Trim().Trim('"'));
    }

    /// <summary>尝试覆写数据根目录；路径非法时保持现状并返回 false 与异常信息。</summary>
    public static bool TrySetOverride(string? directory, [NotNullWhen(false)] out Exception? error)
    {
        try
        {
            SetOverride(directory);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = ex;
            return false;
        }
    }

    public static string Resolve() => _override ?? Resolve(AppContext.BaseDirectory);

    public static string Resolve(string baseDirectory)
    {
        var trimmed = baseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        if (name.StartsWith(AppDirectoryPrefix, StringComparison.OrdinalIgnoreCase)
            && Directory.GetParent(trimmed) is { } parent)
        {
            return parent.FullName;
        }

        return trimmed;
    }
}
