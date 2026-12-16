using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using Sparxie.Contracts.Models;
using Sparxie.Infrastructure.Processes;

namespace Sparxie.Infrastructure.Playtime;

/// <summary>只读获取 Starward 本地记录的游戏总游玩时长（秒）。</summary>
public interface IStarwardPlaytimeReader
{
    /// <summary>按内置游戏 id 与可执行文件路径查询 Starward 总游玩时长（秒）；无数据或未安装时返回 null。</summary>
    long? TryGetTotalSeconds(string? gameId, string? executablePath, IGameRegistry? registry = null);

    /// <summary>按 Starward 的 game_biz 查询总游玩时长（秒）；无数据或未安装时返回 null。</summary>
    long? TryGetTotalSecondsByGameBiz(string? gameBiz);

    /// <summary>主动失效内存缓存，供游戏退出后刷新最新总时长。</summary>
    void InvalidateCache();
}

/// <summary>
/// 只读查询 Starward 本地 SQLite 数据库（StarwardDatabase.db）中的游戏总游玩时长。
/// 始终以 ReadOnly + 无连接池模式打开，绝不创建或写入 Starward 数据库；
/// 库不存在、被占用、表结构不匹配或解析异常时静默降级返回 null 并记日志。
/// </summary>
public sealed class StarwardPlaytimeReader : IStarwardPlaytimeReader
{
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(15);

    private readonly string? _explicitDatabasePath;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _cacheTtl;
    private readonly Action<string, Exception?>? _log;
    private readonly object _gate = new();

    private IReadOnlyDictionary<string, long>? _cachedTotals;
    private DateTimeOffset _cacheExpiresAtUtc = DateTimeOffset.MinValue;
    private long _cacheGeneration;

    public StarwardPlaytimeReader(
        string? databasePath = null,
        TimeProvider? timeProvider = null,
        TimeSpan? cacheTtl = null,
        Action<string, Exception?>? log = null)
    {
        _explicitDatabasePath = string.IsNullOrWhiteSpace(databasePath) ? null : databasePath;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cacheTtl = cacheTtl is { } ttl && ttl >= TimeSpan.Zero ? ttl : DefaultCacheTtl;
        _log = log;
    }

    public long? TryGetTotalSeconds(string? gameId, string? executablePath, IGameRegistry? registry = null)
    {
        var gameBiz = StarwardPlaytimeBridge.ResolveGameBiz(gameId, executablePath, registry);
        return TryGetTotalSecondsByGameBiz(gameBiz);
    }

    public long? TryGetTotalSecondsByGameBiz(string? gameBiz)
    {
        if (string.IsNullOrWhiteSpace(gameBiz))
        {
            return null;
        }

        var totals = GetTotalsSnapshot();
        return totals.TryGetValue(gameBiz.Trim(), out var seconds) && seconds > 0 ? seconds : null;
    }

    public void InvalidateCache()
    {
        lock (_gate)
        {
            _cacheGeneration++;
            _cachedTotals = null;
            _cacheExpiresAtUtc = DateTimeOffset.MinValue;
        }
    }

    private IReadOnlyDictionary<string, long> GetTotalsSnapshot()
    {
        var now = _timeProvider.GetUtcNow();
        long generation;
        lock (_gate)
        {
            if (_cachedTotals is not null && now < _cacheExpiresAtUtc)
            {
                return _cachedTotals;
            }

            generation = _cacheGeneration;
        }

        var loaded = LoadTotalsFromDatabase();
        lock (_gate)
        {
            if (_cacheGeneration == generation)
            {
                _cachedTotals = loaded;
                _cacheExpiresAtUtc = _timeProvider.GetUtcNow() + _cacheTtl;
            }

            return loaded;
        }
    }

    private IReadOnlyDictionary<string, long> LoadTotalsFromDatabase()
    {
        var dbPath = _explicitDatabasePath ?? DiscoverDatabasePath();
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
        {
            return EmptyTotals;
        }

        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 2,
            }.ToString();

            using var connection = new SqliteConnection(connectionString);
            connection.Open();

            var hasStats = TableExists(connection, "PlayTimeStats");
            var hasItems = TableExists(connection, "PlayTimeItem");
            if (!hasStats && !hasItems)
            {
                return EmptyTotals;
            }

            var totalsMs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            if (hasStats)
            {
                AccumulateFromPlayTimeStats(connection, totalsMs);
            }

            if (hasItems)
            {
                AccumulateFromPlayTimeItems(connection, totalsMs, excludeMigratedStats: hasStats);
            }

            var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var (biz, totalMs) in totalsMs)
            {
                var seconds = totalMs / 1000L;
                if (seconds > 0)
                {
                    result[biz] = seconds;
                }
            }

            return result;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException or OverflowException or InvalidCastException or FormatException)
        {
            _log?.Invoke($"只读读取 Starward 数据库失败（已静默降级）：{dbPath}", ex);
            return EmptyTotals;
        }
    }

    private static readonly IReadOnlyDictionary<string, long> EmptyTotals =
        new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

    private static bool TableExists(SqliteConnection connection, string tableName)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", tableName);
        return cmd.ExecuteScalar() is not null;
    }

    private static void AccumulateFromPlayTimeStats(SqliteConnection connection, Dictionary<string, long> totalsMs)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT GameBiz, SUM(CASE WHEN EndTime > StartTime THEN EndTime - StartTime ELSE 0 END)
            FROM PlayTimeStats
            WHERE GameBiz IS NOT NULL AND GameBiz <> ''
            GROUP BY GameBiz;
            """;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1))
            {
                continue;
            }

            var biz = reader.GetString(0).Trim();
            var ms = reader.GetInt64(1);
            if (biz.Length > 0 && ms > 0)
            {
                AddClamped(totalsMs, biz, ms);
            }
        }
    }

    private static void AccumulateFromPlayTimeItems(
        SqliteConnection connection,
        Dictionary<string, long> totalsMs,
        bool excludeMigratedStats)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = excludeMigratedStats
            ? """
              SELECT t.GameBiz, SUM(t.DurationMs)
              FROM (
                  SELECT GameBiz, Pid, MAX(TimeStamp) - MIN(TimeStamp) AS DurationMs
                  FROM PlayTimeItem
                  WHERE GameBiz IS NOT NULL AND GameBiz <> '' AND State IN (1, 2, 3)
                  GROUP BY GameBiz, Pid
                  HAVING MAX(TimeStamp) > MIN(TimeStamp)
              ) t
              WHERE NOT EXISTS (
                  SELECT 1 FROM PlayTimeStats s
                  WHERE s.GameBiz = t.GameBiz AND s.Pid = t.Pid
              )
              GROUP BY t.GameBiz;
              """
            : """
              SELECT t.GameBiz, SUM(t.DurationMs)
              FROM (
                  SELECT GameBiz, Pid, MAX(TimeStamp) - MIN(TimeStamp) AS DurationMs
                  FROM PlayTimeItem
                  WHERE GameBiz IS NOT NULL AND GameBiz <> '' AND State IN (1, 2, 3)
                  GROUP BY GameBiz, Pid
                  HAVING MAX(TimeStamp) > MIN(TimeStamp)
              ) t
              GROUP BY t.GameBiz;
              """;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1))
            {
                continue;
            }

            var biz = reader.GetString(0).Trim();
            var ms = reader.GetInt64(1);
            if (biz.Length > 0 && ms > 0)
            {
                AddClamped(totalsMs, biz, ms);
            }
        }
    }

    private static void AddClamped(Dictionary<string, long> map, string key, long delta)
    {
        if (map.TryGetValue(key, out var existing))
        {
            map[key] = existing > long.MaxValue - delta ? long.MaxValue : existing + delta;
        }
        else
        {
            map[key] = delta;
        }
    }

    /// <summary>
    /// 按优先级探测本机 StarwardDatabase.db：
    /// 1) HKCU\Software\Classes\starward\shell\open\command 安装目录 + config.ini 中的 UserDataFolder；
    /// 2) %LocalAppData%\Starward、%AppData%\Starward 等常见数据目录。
    /// </summary>
    public static string? DiscoverDatabasePath()
    {
        var candidates = new List<string>();

        if (OperatingSystem.IsWindows())
        {
            var installDir = TryGetStarwardInstallDirectoryFromRegistry();
            if (!string.IsNullOrWhiteSpace(installDir))
            {
                AddCandidatesFromDirectory(candidates, installDir);
            }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            AddCandidatesFromDirectory(candidates, Path.Combine(localAppData, "Starward"));
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            AddCandidatesFromDirectory(candidates, Path.Combine(appData, "Starward"));
        }

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static void AddCandidatesFromDirectory(List<string> candidates, string baseDir)
    {
        if (!Directory.Exists(baseDir))
        {
            return;
        }

        var userDataFolder = TryReadUserDataFolderFromConfigIni(Path.Combine(baseDir, "config.ini"));
        if (!string.IsNullOrWhiteSpace(userDataFolder))
        {
            var resolved = Path.IsPathRooted(userDataFolder)
                ? userDataFolder
                : Path.Combine(baseDir, userDataFolder);
            candidates.Add(Path.Combine(resolved, "StarwardDatabase.db"));
        }

        candidates.Add(Path.Combine(baseDir, "Starward_Data", "StarwardDatabase.db"));
        candidates.Add(Path.Combine(baseDir, "StarwardDatabase.db"));
    }

    internal static string? TryReadUserDataFolderFromConfigIni(string configIniPath)
    {
        try
        {
            if (!File.Exists(configIniPath))
            {
                return null;
            }

            foreach (var rawLine in File.ReadLines(configIniPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                {
                    continue;
                }

                const string prefix = "UserDataFolder=";
                if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var value = line[prefix.Length..].Trim().Trim('"');
                    return string.IsNullOrWhiteSpace(value) ? null : value;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 忽略配置读取失败，继续尝试后续候选路径。
        }

        return null;
    }

    internal static string? ExtractExecutableDirectoryFromCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var trimmed = command.Trim();
        string exePath;
        if (trimmed.StartsWith('"'))
        {
            var endQuote = trimmed.IndexOf('"', 1);
            if (endQuote <= 1)
            {
                return null;
            }

            exePath = trimmed[1..endQuote];
        }
        else
        {
            var space = trimmed.IndexOf(' ');
            exePath = space > 0 ? trimmed[..space] : trimmed;
        }

        return Path.GetDirectoryName(exePath);
    }

    private static string? TryGetStarwardInstallDirectoryFromRegistry()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\starward\shell\open\command");
            var command = key?.GetValue(null) as string;
            return ExtractExecutableDirectoryFromCommand(command);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return null;
        }
    }
}
