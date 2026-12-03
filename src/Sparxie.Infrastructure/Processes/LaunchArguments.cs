using System.Globalization;
using Sparxie.Contracts.Models;

namespace Sparxie.Infrastructure.Processes;

/// <summary>
/// 由启动设置生成传给游戏进程的命令行参数。原神 / 星铁的分辨率和全屏走注册表，这里只负责无边框和附加参数；
/// 绝区零不碰注册表，分辨率和全屏改用 Unity 的 <c>-screen-width / -screen-height / -screen-fullscreen</c> 参数。
/// </summary>
public static class LaunchArguments
{
    /// <summary>Unity 的无边框窗口参数。</summary>
    public const string Borderless = "-popupwindow";

    public const string ScreenWidth = "-screen-width";
    public const string ScreenHeight = "-screen-height";
    public const string ScreenFullscreen = "-screen-fullscreen";

    public static string Build(bool borderless, string? extraArguments) =>
        Build(new LaunchSettings { Borderless = borderless, ExtraArguments = extraArguments });

    /// <param name="launch">启动设置。</param>
    /// <param name="game">内置游戏类型；传绝区零时才会把分辨率 / 全屏转成 Unity 参数，其余情况（含插件游戏）不带。</param>
    public static string Build(LaunchSettings? launch, GameType? game = null)
    {
        var parts = new List<string>();
        var extra = launch?.ExtraArguments?.Trim() ?? string.Empty;
        var extraTokens = extra.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // 无边框：自动注入，用户在附加参数里已经写了就不重复。
        if (launch?.Borderless == true && !HasToken(extraTokens, Borderless))
        {
            parts.Add(Borderless);
        }

        // 与注册表一致：开了任意一项覆盖，没存过的字段用默认值补齐；用户在附加参数里自己写了的以用户为准。
        if (game == GameType.ZenlessZoneZero && launch is { } && !IsResolutionUntouched(launch))
        {
            var effective = GameRegistrySettings.EffectiveLaunch(launch);
            AddUnityArgument(parts, extraTokens, ScreenWidth, effective.Width!.Value.ToString(CultureInfo.InvariantCulture));
            AddUnityArgument(parts, extraTokens, ScreenHeight, effective.Height!.Value.ToString(CultureInfo.InvariantCulture));
            AddUnityArgument(parts, extraTokens, ScreenFullscreen, effective.Fullscreen == true ? "1" : "0");
        }

        if (extra.Length > 0)
        {
            parts.Add(extra);
        }

        return string.Join(' ', parts);
    }

    private static bool IsResolutionUntouched(LaunchSettings launch) =>
        launch.Width is null && launch.Height is null && launch.Fullscreen is null;

    private static bool HasToken(string[] tokens, string name) =>
        tokens.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static void AddUnityArgument(List<string> parts, string[] extraTokens, string name, string value)
    {
        if (!HasToken(extraTokens, name))
        {
            parts.Add($"{name} {value}");
        }
    }
}
