using System.ComponentModel;
using System.Diagnostics;
using Sparxie.Contracts.Models;
using Sparxie.Infrastructure.Processes;

namespace Sparxie.Infrastructure.Playtime;

/// <summary>
/// 可选联动 Starward 游戏计时：通过 <c>starward://playtime/{game_biz}?pid={pid}</c> 协议通知 Starward，
/// 不直接读写 Starward 的数据库；未启用、非内置游戏、缺少 PID 或未安装 Starward 时静默跳过。
/// </summary>
public static class StarwardPlaytimeBridge
{
    public static string? ResolveGameBiz(GameType game, GameServer server) => (game, server) switch
    {
        (GameType.Genshin, GameServer.Cn) => "hk4e_cn",
        (GameType.Genshin, GameServer.Global) => "hk4e_global",
        (GameType.StarRail, GameServer.Cn) => "hkrpg_cn",
        (GameType.StarRail, GameServer.Global) => "hkrpg_global",
        (GameType.ZenlessZoneZero, GameServer.Cn) => "nap_cn",
        (GameType.ZenlessZoneZero, GameServer.Global) => "nap_global",
        _ => null,
    };

    public static string? ResolveGameBiz(string? gameId, GameServer server) =>
        GameIds.TryGetBuiltIn(gameId, out var game) ? ResolveGameBiz(game, server) : null;

    /// <summary>按内置游戏 id 与安装路径推断 Starward 的 game_biz；第三方插件或未知游戏返回 null。</summary>
    public static string? ResolveGameBiz(string? gameId, string? executablePath, IGameRegistry? registry = null)
    {
        if (!GameIds.TryGetBuiltIn(gameId, out var game) || string.IsNullOrWhiteSpace(executablePath))
        {
            return null;
        }

        var server = ServerLabelDetector.Detect(game, executablePath, registry) switch
        {
            ServerLabelDetector.Cn or ServerLabelDetector.Bilibili => GameServer.Cn,
            ServerLabelDetector.Global or ServerLabelDetector.Steam => GameServer.Global,
            _ => GameServer.Unknown,
        };
        return ResolveGameBiz(game, server);
    }

    public static Uri? BuildPlaytimeUri(string? gameBiz, int pid)
    {
        if (string.IsNullOrWhiteSpace(gameBiz) || pid <= 0)
        {
            return null;
        }

        return new Uri($"starward://playtime/{gameBiz.Trim()}?pid={pid}", UriKind.Absolute);
    }

    /// <summary>仅在启用开关、PID 有效且命中内置 game_biz 时唤起协议；调用失败记日志并返回 false，绝不中断游戏启动。</summary>
    public static bool TryNotifyGameStarted(
        bool enabled,
        string? gameId,
        string? executablePath,
        int pid,
        IGameRegistry? registry = null,
        Action<Uri>? openUri = null,
        Action<string, Exception?>? log = null)
    {
        if (!enabled || pid <= 0)
        {
            return false;
        }

        var gameBiz = ResolveGameBiz(gameId, executablePath, registry);
        var uri = BuildPlaytimeUri(gameBiz, pid);
        if (uri is null)
        {
            return false;
        }

        try
        {
            (openUri ?? OpenWithShell)(uri);
            log?.Invoke($"已通知 Starward 计时：{uri}", null);
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            log?.Invoke($"联动 Starward 计时失败（可能未安装 Starward）：{uri}", ex);
            return false;
        }
    }

    private static void OpenWithShell(Uri uri)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = uri.AbsoluteUri,
            UseShellExecute = true,
        });
    }
}
