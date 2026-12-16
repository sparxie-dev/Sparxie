using System.Text;

namespace Sparxie.Desktop.Services;

/// <summary>
/// 桌面端启动参数解析：支持常规 sparxie:// URI 以及用于 E2E 测试隔离的 --data-dir / --instance-id。
/// </summary>
public sealed record StartupArguments(string? StartupUri, string? DataDir, string? InstanceId)
{
    private const string DataDirFlag = "--data-dir";
    private const string InstanceIdFlag = "--instance-id";
    private const int MaxInstanceIdLength = 64;

    public string ResolveInstanceName(string defaultName = "Sparxie")
    {
        if (string.IsNullOrWhiteSpace(InstanceId))
        {
            return defaultName;
        }

        var trimmed = InstanceId.Trim();
        var sb = new StringBuilder(Math.Min(trimmed.Length, MaxInstanceIdLength));
        foreach (var ch in trimmed)
        {
            if (sb.Length >= MaxInstanceIdLength)
            {
                break;
            }

            if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('_');
            }
        }

        return sb.Length == 0 ? defaultName : $"{defaultName}.{sb}";
    }

    public static StartupArguments Parse(IEnumerable<string> rawArguments)
    {
        var args = rawArguments.Where(static a => !string.IsNullOrWhiteSpace(a)).ToList();
        string? dataDir = null;
        string? instanceId = null;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i].Trim();
            if (TryReadOption(arg, args, ref i, DataDirFlag, out var dirValue))
            {
                dataDir = dirValue;
                continue;
            }

            if (TryReadOption(arg, args, ref i, InstanceIdFlag, out var idValue))
            {
                instanceId = idValue;
            }
        }

        var startupUri = UrlProtocol.FindUriArgument(args);
        return new StartupArguments(startupUri, dataDir, instanceId);
    }

    private static bool TryReadOption(string current, IReadOnlyList<string> args, ref int index, string flag, out string? value)
    {
        if (string.Equals(current, flag, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 < args.Count)
            {
                value = args[++index].Trim().Trim('"');
                return true;
            }

            value = null;
            return true;
        }

        var prefix = flag + "=";
        if (current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = current[prefix.Length..].Trim().Trim('"');
            return true;
        }

        value = null;
        return false;
    }
}
