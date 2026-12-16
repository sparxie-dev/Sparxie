using System.Text.Json;
using Sparxie.Infrastructure.Configuration;

namespace Sparxie.Infrastructure.Playtime;

/// <summary>单个配置的累计游玩记录。</summary>
public sealed record PlaytimeRecord(long TotalSeconds, DateTimeOffset? LastPlayedUtc)
{
    public static readonly PlaytimeRecord Empty = new(0, null);
}

/// <summary>
/// playtime.json 存储：按 profileId 原子持久化累计游玩时长与最后游玩时间。
/// 文件缺失或损坏时视为空记录，不阻断启动器正常运行。
/// </summary>
public sealed class PlaytimeStore(string path)
{
    private sealed record Document(int Version, Dictionary<string, PlaytimeRecord> Profiles);

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object _gate = new();

    public string Path { get; } = path;

    /// <summary>某条配置的游戏时长成功落盘后触发（在锁外回调）。</summary>
    public event Action<string, PlaytimeRecord>? Updated;

    public IReadOnlyDictionary<string, PlaytimeRecord> LoadAll()
    {
        lock (_gate)
        {
            return LoadMapLocked();
        }
    }

    public PlaytimeRecord Get(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return PlaytimeRecord.Empty;
        }

        lock (_gate)
        {
            return LoadMapLocked().TryGetValue(profileId, out var record) ? record : PlaytimeRecord.Empty;
        }
    }

    /// <summary>把增量秒数原子累加到指定配置；非正增量不写盘。</summary>
    public PlaytimeRecord AddSeconds(string profileId, long deltaSeconds, DateTimeOffset playedAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        if (deltaSeconds <= 0)
        {
            return Get(profileId);
        }

        PlaytimeRecord updated;
        lock (_gate)
        {
            var map = LoadMapLocked();
            var existing = map.TryGetValue(profileId, out var current) ? current : PlaytimeRecord.Empty;
            var total = existing.TotalSeconds > long.MaxValue - deltaSeconds
                ? long.MaxValue
                : existing.TotalSeconds + deltaSeconds;
            var utc = playedAtUtc.ToUniversalTime();
            var lastPlayed = existing.LastPlayedUtc is { } prev && prev > utc ? prev : utc;

            updated = new PlaytimeRecord(total, lastPlayed);
            map[profileId] = updated;
            SaveLocked(map);
        }

        Updated?.Invoke(profileId, updated);
        return updated;
    }

    /// <summary>将累计秒数格式化为简洁中文时长（0 秒返回空串，供界面隐藏）。</summary>
    public static string FormatDuration(long totalSeconds)
    {
        if (totalSeconds <= 0)
        {
            return string.Empty;
        }

        if (totalSeconds < 60)
        {
            return "< 1 分钟";
        }

        if (totalSeconds < 3600)
        {
            return $"{totalSeconds / 60} 分钟";
        }

        // 用整数十分之一小时（360 秒）截断，避免浮点舍入误差与跨区域小数点差异。
        var tenths = totalSeconds / 360;
        var whole = tenths / 10;
        var frac = tenths % 10;
        return frac == 0 ? $"{whole} 小时" : $"{whole}.{frac} 小时";
    }

    /// <summary>
    /// 双口径游玩时长展示：同步到 Starward 总时长时区分「触屏」与「总计」；
    /// 未同步到 Starward 时保持简洁单口径，0 秒返回空串供界面隐藏。
    /// </summary>
    public static string FormatDualDisplay(long touchSeconds, long? starwardTotalSeconds, bool prefixSingleWithLabel = false)
    {
        var touchText = FormatDuration(touchSeconds);
        var totalText = starwardTotalSeconds is > 0 ? FormatDuration(starwardTotalSeconds.Value) : string.Empty;

        if (totalText.Length > 0)
        {
            return touchText.Length > 0
                ? $"触屏 {touchText} · 总计 {totalText}"
                : $"总计 {totalText}";
        }

        if (touchText.Length == 0)
        {
            return string.Empty;
        }

        return prefixSingleWithLabel ? $"已游玩 {touchText}" : touchText;
    }

    /// <summary>双口径游玩时长悬停提示文本。</summary>
    public static string FormatDualTooltip(long touchSeconds, long? starwardTotalSeconds)
    {
        var touchText = FormatDuration(touchSeconds);
        var totalText = starwardTotalSeconds is > 0 ? FormatDuration(starwardTotalSeconds.Value) : string.Empty;

        if (totalText.Length > 0)
        {
            return touchText.Length > 0
                ? $"触屏时间 {touchText} · 总时间 {totalText}（Starward）"
                : $"总时间 {totalText}（Starward）";
        }

        return touchText.Length > 0 ? $"已游玩 {touchText}" : string.Empty;
    }

    private Dictionary<string, PlaytimeRecord> LoadMapLocked()
    {
        try
        {
            if (!File.Exists(Path))
            {
                return new Dictionary<string, PlaytimeRecord>(StringComparer.Ordinal);
            }

            using var stream = File.OpenRead(Path);
            var document = JsonSerializer.Deserialize<Document>(stream, Options);
            var result = new Dictionary<string, PlaytimeRecord>(StringComparer.Ordinal);
            if (document?.Profiles is null)
            {
                return result;
            }

            foreach (var (id, record) in document.Profiles)
            {
                if (string.IsNullOrWhiteSpace(id) || record is null)
                {
                    continue;
                }

                var seconds = Math.Max(0, record.TotalSeconds);
                var lastPlayed = record.LastPlayedUtc?.ToUniversalTime();
                if (seconds > 0 || lastPlayed is not null)
                {
                    result[id] = new PlaytimeRecord(seconds, lastPlayed);
                }
            }

            return result;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new Dictionary<string, PlaytimeRecord>(StringComparer.Ordinal);
        }
    }

    private void SaveLocked(Dictionary<string, PlaytimeRecord> map)
    {
        var ordered = new Dictionary<string, PlaytimeRecord>(StringComparer.Ordinal);
        foreach (var key in map.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            ordered[key] = map[key];
        }

        var document = new Document(1, ordered);
        AtomicFile.WriteAllTextAtomic(Path, JsonSerializer.Serialize(document, Options));
    }
}

/// <summary>
/// 单局运行中会话的增量计时器：按固定心跳周期（默认 60 秒）与会话结束时仅提交自上次刷盘后的增量，
/// 并对单次刷盘增量设上限、忽略时钟回拨，避免进程崩溃、系统休眠或改表导致时长虚增。
/// </summary>
public sealed class PlaytimeSession : IDisposable
{
    public static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(60);

    /// <summary>单次刷盘允许提交的最大增量（默认 2 倍心跳周期），吸收短时卡顿同时截断睡眠/跳时虚增。</summary>
    public static readonly TimeSpan DefaultMaxDeltaPerFlush = TimeSpan.FromSeconds(120);

    private readonly PlaytimeStore _store;
    private readonly string _profileId;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _maxDeltaPerFlush;
    private readonly Action<Exception>? _onError;
    private readonly object _gate = new();

    private ITimer? _timer;
    private DateTimeOffset _lastFlushUtc;
    private bool _completed;

    public PlaytimeSession(
        PlaytimeStore store,
        string profileId,
        TimeProvider? timeProvider = null,
        TimeSpan? heartbeatInterval = null,
        TimeSpan? maxDeltaPerFlush = null,
        Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);

        var interval = heartbeatInterval ?? DefaultHeartbeatInterval;
        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(heartbeatInterval), interval, "心跳间隔必须大于 0");
        }

        var maxDelta = maxDeltaPerFlush ?? TimeSpan.FromTicks(interval.Ticks * 2);
        if (maxDelta <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDeltaPerFlush), maxDelta, "单次最大增量必须大于 0");
        }

        _store = store;
        _profileId = profileId;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxDeltaPerFlush = maxDelta;
        _onError = onError;
        _lastFlushUtc = _timeProvider.GetUtcNow();
        _timer = _timeProvider.CreateTimer(OnHeartbeatTick, null, interval, interval);
    }

    /// <summary>提交自上次刷盘以来经过的增量秒数，返回本次实际落盘的秒数。</summary>
    public long Flush()
    {
        lock (_gate)
        {
            return FlushLocked();
        }
    }

    /// <summary>结束会话计时：停掉心跳定时器并执行最后一次增量刷盘。幂等。</summary>
    public long Complete()
    {
        ITimer? timer;
        long committed;
        lock (_gate)
        {
            if (_completed)
            {
                return 0;
            }

            committed = FlushLocked();
            _completed = true;
            timer = _timer;
            _timer = null;
        }

        timer?.Dispose();
        return committed;
    }

    public void Dispose() => Complete();

    private void OnHeartbeatTick(object? state) => Flush();

    private long FlushLocked()
    {
        if (_completed)
        {
            return 0;
        }

        var now = _timeProvider.GetUtcNow();
        var elapsed = now - _lastFlushUtc;
        if (elapsed <= TimeSpan.Zero)
        {
            // 系统时钟回拨：忽略负值并重置基线，确保后续正向运行恢复计时。
            _lastFlushUtc = now;
            return 0;
        }

        var capped = elapsed > _maxDeltaPerFlush;
        if (capped)
        {
            elapsed = _maxDeltaPerFlush;
        }

        var wholeSeconds = (long)elapsed.TotalSeconds;
        if (wholeSeconds <= 0)
        {
            return 0;
        }

        try
        {
            _store.AddSeconds(_profileId, wholeSeconds, now);
            // 未触发上限时只前进已提交的整秒，保留亚秒余量；触发上限（休眠/跳时）时直接对齐当前时刻。
            _lastFlushUtc = capped ? now : _lastFlushUtc.AddSeconds(wholeSeconds);
            return wholeSeconds;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _onError?.Invoke(ex);
            return 0;
        }
    }
}
