using System.Text;

namespace Sparxie.Desktop.Services;

public enum UrlProtocolAction
{
    Open,
    Launch,
}

public sealed record UrlProtocolCommand(UrlProtocolAction Action, string? ProfileId = null);

public enum UrlProtocolOutcome
{
    Opened,
    Launched,
    Cancelled,
    AlreadyRunning,
    UnknownProfile,
    InvalidUri,
}

/// <summary>
/// sparxie:// 自定义协议解析与校验。
/// 不走 System.Uri 的路径规范化（它会悄悄把 a/../b 折叠或把反斜杠改斜杠），直接按段解析并严格拒绝非法字符。
/// </summary>
public static class UrlProtocol
{
    public const string Scheme = "sparxie";
    public const string SchemePrefix = "sparxie://";
    public const int MaxUriLength = 512;
    public const int MaxProfileIdLength = 128;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>从命令行参数中提取第一个 sparxie: 协议参数（含格式错误的，以便向用户给出可见提示）。</summary>
    public static string? FindUriArgument(IEnumerable<string> args)
    {
        foreach (var arg in args)
        {
            if (arg.StartsWith($"{Scheme}:", StringComparison.OrdinalIgnoreCase))
            {
                return arg;
            }
        }

        return null;
    }

    public static bool TryParse(string? rawUri, out UrlProtocolCommand? command, out string? error)
    {
        command = null;
        error = null;

        if (string.IsNullOrEmpty(rawUri))
        {
            error = "协议链接为空";
            return false;
        }

        if (rawUri.Length > MaxUriLength)
        {
            error = $"协议链接超过 {MaxUriLength} 个字符";
            return false;
        }

        if (rawUri.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            error = "协议链接包含空白或控制字符";
            return false;
        }

        if (!rawUri.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            error = $"不支持的协议头（仅支持 {SchemePrefix}）";
            return false;
        }

        var rest = rawUri[SchemePrefix.Length..];
        if (rest.Length == 0)
        {
            error = "协议链接缺少动作";
            return false;
        }

        if (rest.IndexOfAny(['?', '#', '\\', '@', ':']) >= 0)
        {
            error = "协议链接包含不支持的分隔符、查询参数或片段";
            return false;
        }

        var segments = rest.Split('/');
        var action = segments[0];

        if (string.Equals(action, "open", StringComparison.OrdinalIgnoreCase))
        {
            // 浏览器常把无路径的 authority 规范化为末尾带一个斜杠（sparxie://open/）。
            if (segments.Length == 1 || (segments.Length == 2 && segments[1].Length == 0))
            {
                command = new UrlProtocolCommand(UrlProtocolAction.Open);
                return true;
            }

            error = "sparxie://open 不接受额外路径段";
            return false;
        }

        if (string.Equals(action, "launch", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length != 2 || segments[1].Length == 0)
            {
                error = "格式应为 sparxie://launch/<配置ID>";
                return false;
            }

            if (!TryUnescapeSegment(segments[1], out var profileId))
            {
                error = "配置 ID 包含无效的 URL 编码";
                return false;
            }

            if (!IsValidProfileId(profileId))
            {
                error = "配置 ID 包含非法字符";
                return false;
            }

            command = new UrlProtocolCommand(UrlProtocolAction.Launch, profileId);
            return true;
        }

        error = $"不支持的协议动作：{action}";
        return false;
    }

    public static bool IsValidProfileId(string? profileId)
    {
        if (string.IsNullOrEmpty(profileId) || profileId.Length > MaxProfileIdLength)
        {
            return false;
        }

        if (profileId is "." or ".." || profileId.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ch in profileId)
        {
            if (char.IsWhiteSpace(ch)
                || char.IsControl(ch)
                || ch is '/' or '\\' or '?' or '#' or '%' or '"' or '\'' or '<' or '>' or '|' or '*' or ':')
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryUnescapeSegment(string segment, out string decoded)
    {
        if (!segment.Contains('%'))
        {
            decoded = segment;
            return true;
        }

        var result = new StringBuilder(segment.Length);
        var bytes = new List<byte>();

        for (var i = 0; i < segment.Length; i++)
        {
            if (segment[i] != '%')
            {
                if (!FlushPercentBytes(bytes, result))
                {
                    decoded = string.Empty;
                    return false;
                }

                result.Append(segment[i]);
                continue;
            }

            if (i + 2 >= segment.Length)
            {
                decoded = string.Empty;
                return false;
            }

            var hi = HexValue(segment[i + 1]);
            var lo = HexValue(segment[i + 2]);
            if (hi < 0 || lo < 0)
            {
                decoded = string.Empty;
                return false;
            }

            bytes.Add((byte)((hi << 4) | lo));
            i += 2;
        }

        if (!FlushPercentBytes(bytes, result))
        {
            decoded = string.Empty;
            return false;
        }

        decoded = result.ToString();
        return true;
    }

    private static bool FlushPercentBytes(List<byte> bytes, StringBuilder target)
    {
        if (bytes.Count == 0)
        {
            return true;
        }

        try
        {
            target.Append(StrictUtf8.GetString(bytes.ToArray()));
            bytes.Clear();
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };
}
