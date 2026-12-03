using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Sparxie.Contracts.Models;
using Sparxie.Infrastructure.Configuration;

namespace Sparxie.Infrastructure.Processes;

/// <summary>游戏注册表访问（相对 HKCU）。抽象出来便于单元测试，不碰真实的游戏设置。</summary>
public interface IGameRegistry
{
    bool KeyExists(string subKey);

    int? GetDword(string subKey, string name);

    byte[]? GetBytes(string subKey, string name);

    /// <summary>直接子键名；键不存在返回空。</summary>
    IReadOnlyList<string> GetSubKeyNames(string subKey);

    string? GetString(string subKey, string name);

    void SetDword(string subKey, string name, int value);

    void SetBytes(string subKey, string name, byte[] value);

    void SetString(string subKey, string name, string value);

    /// <summary>删除一个值；键或值不存在时什么都不做。</summary>
    void DeleteValue(string subKey, string name);
}

/// <summary>HKCU 下的真实实现；<paramref name="root"/> 只在测试里用来指向临时键。</summary>
public sealed class CurrentUserGameRegistry : IGameRegistry
{
    private readonly string _root;

    public CurrentUserGameRegistry(string root = "")
    {
        _root = root;
    }

    private string Full(string subKey) => _root.Length == 0 ? subKey : _root + "\\" + subKey;

    public bool KeyExists(string subKey)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Full(subKey));
        return key is not null;
    }

    public int? GetDword(string subKey, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Full(subKey));
        return key?.GetValue(name) is int value ? value : null;
    }

    public byte[]? GetBytes(string subKey, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Full(subKey));
        return key?.GetValue(name) as byte[];
    }

    public IReadOnlyList<string> GetSubKeyNames(string subKey)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Full(subKey));
        return key?.GetSubKeyNames() ?? [];
    }

    public string? GetString(string subKey, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Full(subKey));
        return key?.GetValue(name) as string;
    }

    public void SetDword(string subKey, string name, int value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Full(subKey));
        key.SetValue(name, value, RegistryValueKind.DWord);
    }

    public void SetBytes(string subKey, string name, byte[] value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Full(subKey));
        key.SetValue(name, value, RegistryValueKind.Binary);
    }

    public void SetString(string subKey, string name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Full(subKey));
        key.SetValue(name, value, RegistryValueKind.String);
    }

    public void DeleteValue(string subKey, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Full(subKey), writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }
}

/// <summary>一次写入的结果：写了哪些键、跳过了什么，供日志 / 调试提示使用。</summary>
public sealed record GameRegistryResult(IReadOnlyList<string> WrittenKeys, string? Note)
{
    public bool Applied => WrittenKeys.Count > 0;
}

/// <summary>
/// 启动前把分辨率 / 全屏写入游戏自己的注册表设置（做法参考 Starward 的 GameSettingService）。
/// 只写已存在的游戏键（游戏从未运行过时没有这个键，跳过并说明，不凭空创建）。
/// 星铁国服与国际服的 EXE 同名，无法按 EXE 区分，存在几个键就都写。
/// 绝区零不写注册表：分辨率 / 全屏改走 Unity 命令行参数，见 <see cref="LaunchArguments"/>。
/// </summary>
public static class GameRegistrySettings
{
    /// <summary>启动设置里没存过分辨率 / 全屏时用的默认值（3840×2160 全屏，即 4K）。</summary>
    public const int DefaultWidth = 3840;
    public const int DefaultHeight = 2160;

    /// <summary>这款游戏的分辨率 / 全屏是否通过注册表写入（绝区零走命令行参数，不碰注册表）。</summary>
    public static bool UsesRegistry(GameType game) => game != GameType.ZenlessZoneZero;

    private static readonly object BackupGate = new();
    private static long _generationCounter;

    /// <summary>
    /// 启动前的完整流程：先备份我们要改的注册表值（before），再写入覆盖值并采集写入后的快照（after）。
    /// 返回的备份在游戏进程退出后交给 <see cref="Restore(GameRegistryBackup, IGameRegistry)"/> 按三方比对恢复。
    /// 没存过的字段用默认值（3840×2160、全屏）。
    /// </summary>
    public static (GameRegistryResult Result, GameRegistryBackup Backup) ApplyWithBackup(
        GameType game, string executablePath, LaunchSettings? launch, IGameRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (!UsesRegistry(game) || launch is null || (launch.Width is null && launch.Height is null && launch.Fullscreen is null))
        {
            return (new GameRegistryResult([], null), new GameRegistryBackup()); // 开关没开 / 这款游戏不走注册表：不碰游戏自己的设置
        }

        var effective = EffectiveLaunch(launch);
        var backup = CaptureBefore(game, executablePath, registry);
        var result = Apply(game, executablePath, effective, registry);
        if (result.Applied && !backup.IsEmpty)
        {
            backup.CaptureAfter(registry);
        }

        return (result, backup);
    }

    /// <summary>
    /// 带两阶段原子落盘与遗留协调的启动前流程：先处理磁盘上上次遗留的备份，写入前落盘 <c>before</c>，
    /// 写入完成后追加 <c>after</c>；中途异常退出时磁盘保留不含 <c>after</c> 的备份，供下次整块回滚。
    /// </summary>
    public static (GameRegistryResult Result, GameRegistryBackup Backup) ApplyWithBackup(
        GameType game, string executablePath, LaunchSettings? launch, IGameRegistry registry, string backupFilePath, string? sessionId = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupFilePath);

        lock (BackupGate)
        {
            // 先协调上次异常退出遗留的备份，即使本次关闭了覆盖开关也要先恢复并清理。
            ReconcileLeftoverCore(backupFilePath, registry);

            if (!UsesRegistry(game) || launch is null || (launch.Width is null && launch.Height is null && launch.Fullscreen is null))
            {
                return (new GameRegistryResult([], null), new GameRegistryBackup());
            }

            var effective = EffectiveLaunch(launch);
            var backup = CaptureBefore(game, executablePath, registry);
            backup.SessionId = string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString("N") : sessionId;
            backup.Generation = Interlocked.Increment(ref _generationCounter);

            if (backup.IsEmpty)
            {
                return (Apply(game, executablePath, effective, registry), backup);
            }

            WriteBackupFile(backupFilePath, backup);

            var result = Apply(game, executablePath, effective, registry);
            if (!result.Applied)
            {
                TryDeleteFile(backupFilePath);
                return (result, new GameRegistryBackup());
            }

            backup.CaptureAfter(registry);
            WriteBackupFile(backupFilePath, backup);
            return (result, backup);
        }
    }

    /// <summary>按三方比对把备份里的值写回（原来没有的值仅在未改动时删掉；无 after 快照时整块回滚 before）。</summary>
    public static void Restore(GameRegistryBackup backup, IGameRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(backup);
        ArgumentNullException.ThrowIfNull(registry);
        backup.Restore(registry);
    }

    /// <summary>
    /// 带代际保护的会话恢复：仅当磁盘备份仍属于本次会话时执行三方比对恢复并删除备份文件，
    /// 避免旧会话延迟还原覆盖新会话的写入。
    /// </summary>
    public static bool Restore(GameRegistryBackup? backup, string backupFilePath, IGameRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupFilePath);

        if (backup is null || backup.IsEmpty)
        {
            return false;
        }

        lock (BackupGate)
        {
            if (!File.Exists(backupFilePath))
            {
                return false;
            }

            var onDisk = GameRegistryBackup.FromJson(File.ReadAllText(backupFilePath));
            if (onDisk is not null && !IsSameSession(backup, onDisk))
            {
                return false;
            }

            backup.Restore(registry);
            File.Delete(backupFilePath);
            return true;
        }
    }

    /// <summary>协调并清理上次异常退出遗留的磁盘备份（有 after 按三方比对，无 after 整块回滚 before）。</summary>
    public static bool ReconcileLeftover(string backupFilePath, IGameRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupFilePath);

        lock (BackupGate)
        {
            return ReconcileLeftoverCore(backupFilePath, registry);
        }
    }

    private static bool ReconcileLeftoverCore(string backupFilePath, IGameRegistry registry)
    {
        if (!File.Exists(backupFilePath))
        {
            return false;
        }

        var backup = GameRegistryBackup.FromJson(File.ReadAllText(backupFilePath));
        backup?.Restore(registry);
        File.Delete(backupFilePath);
        return backup is not null;
    }

    /// <summary>只要开了任意一项覆盖，没存过的字段就用默认值（3840×2160、全屏）补齐。</summary>
    internal static LaunchSettings EffectiveLaunch(LaunchSettings launch) => new()
    {
        Width = launch.Width ?? DefaultWidth,
        Height = launch.Height ?? DefaultHeight,
        Fullscreen = launch.Fullscreen ?? true,
    };

    private static GameRegistryBackup CaptureBefore(GameType game, string executablePath, IGameRegistry registry)
    {
        var backup = new GameRegistryBackup();
        foreach (var key in CandidateKeys(game, executablePath, registry))
        {
            if (registry.KeyExists(key))
            {
                backup.Capture(registry, key, ManagedValues(game));
            }
        }

        return backup;
    }

    private static void WriteBackupFile(string backupFilePath, GameRegistryBackup backup)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(backupFilePath)!);
        AtomicFile.WriteAllTextAtomic(backupFilePath, backup.ToJson());
    }

    private static bool IsSameSession(GameRegistryBackup expected, GameRegistryBackup onDisk)
    {
        if (!string.IsNullOrEmpty(expected.SessionId) && !string.IsNullOrEmpty(onDisk.SessionId)
            && !string.Equals(expected.SessionId, onDisk.SessionId, StringComparison.Ordinal))
        {
            return false;
        }

        return expected.Generation <= 0 || onDisk.Generation <= 0 || onDisk.Generation == expected.Generation;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响主流程
        }
    }

    /// <summary>某款游戏里我们会改写的值名。</summary>
    private static string[] ManagedValues(GameType game) => game switch
    {
        GameType.Genshin => [ResolutionWidth, ResolutionHeight, IsFullscreen],
        GameType.StarRail => [ResolutionWidth, ResolutionHeight, FullscreenMode, StarRailResolution],
        _ => [],
    };

    public const string FullscreenMode = "Screenmanager Fullscreen mode_h3630240806"; // 1 全屏，3 窗口
    public const string IsFullscreen = "Screenmanager Is Fullscreen mode_h3981298716"; // 原神：0/1
    public const string ResolutionWidth = "Screenmanager Resolution Width_h182942802";
    public const string ResolutionHeight = "Screenmanager Resolution Height_h2627697771";
    public const string StarRailResolution = "GraphicsSettings_PCResolution_h431323223"; // JSON（UTF-8，结尾 \0）

    private const string GenshinCn = @"Software\miHoYo\原神";
    private const string GenshinGlobal = @"Software\miHoYo\Genshin Impact";
    private const string StarRailCn = @"Software\miHoYo\崩坏：星穹铁道";
    private const string StarRailGlobal = @"Software\Cognosphere\Star Rail";

    /// <summary>
    /// 这份 EXE 对应的游戏注册表键。原神靠 EXE 名区分国服 / 国际服；星铁 EXE 同名，
    /// 先像 Starward 那样现场读取米哈游启动器登记的游戏安装路径来认服务器，认不出（没有登记，如手动解压的安装）时两个键都候选。
    /// 绝区零不走注册表，没有候选键。
    /// </summary>
    public static IReadOnlyList<string> CandidateKeys(GameType game, string executablePath, IGameRegistry? registry = null)
    {
        if (!UsesRegistry(game))
        {
            return [];
        }

        if (game == GameType.Genshin)
        {
            var exe = Path.GetFileName(executablePath);
            return [string.Equals(exe, "GenshinImpact.exe", StringComparison.OrdinalIgnoreCase) ? GenshinGlobal : GenshinCn];
        }

        return InstalledServerLocator.Resolve(game, executablePath, registry) switch
        {
            GameServer.Cn => [StarRailCn],
            GameServer.Global => [StarRailGlobal],
            _ => [StarRailCn, StarRailGlobal],
        };
    }

    public static GameRegistryResult Apply(GameType game, string executablePath, LaunchSettings? launch, IGameRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (!UsesRegistry(game) || launch is null || (launch.Width is null && launch.Height is null && launch.Fullscreen is null))
        {
            return new GameRegistryResult([], null);
        }

        var written = new List<string>();
        foreach (var key in CandidateKeys(game, executablePath, registry))
        {
            if (!registry.KeyExists(key))
            {
                continue;
            }

            WriteOne(game, key, launch, registry);
            written.Add(key);
        }

        return new GameRegistryResult(
            written,
            written.Count == 0 ? "游戏还没有运行过（没有找到它的注册表设置），分辨率 / 窗口模式本次未写入" : null);
    }

    private static void WriteOne(GameType game, string key, LaunchSettings launch, IGameRegistry registry)
    {
        var fullscreen = launch.Fullscreen;

        if (launch.Width is { } width && launch.Height is { } height)
        {
            registry.SetDword(key, ResolutionWidth, width);
            registry.SetDword(key, ResolutionHeight, height);
        }

        if (fullscreen is { } full)
        {
            if (game == GameType.Genshin)
            {
                registry.SetDword(key, IsFullscreen, full ? 1 : 0);
            }
            else
            {
                registry.SetDword(key, FullscreenMode, full ? 1 : 3);
            }
        }

        if (game == GameType.StarRail)
        {
            WriteStarRailResolutionJson(key, launch, fullscreen, registry);
        }
    }

    /// <summary>星铁另有一份 JSON：只改我们要改的字段，其余沿用游戏已有的值；没有已有值又缺宽高时不写。</summary>
    private static void WriteStarRailResolutionJson(string key, LaunchSettings launch, bool? fullscreen, IGameRegistry registry)
    {
        JsonObject node;
        var existing = registry.GetBytes(key, StarRailResolution);
        try
        {
            node = existing is null
                ? new JsonObject()
                : JsonNode.Parse(Encoding.UTF8.GetString(existing).TrimEnd('\0')) as JsonObject ?? new JsonObject();
        }
        catch (System.Text.Json.JsonException)
        {
            node = new JsonObject();
        }

        if (launch.Width is { } width && launch.Height is { } height)
        {
            node["width"] = width;
            node["height"] = height;
        }

        if (fullscreen is { } full)
        {
            node["isFullScreen"] = full;
        }

        if (node["width"] is null || node["height"] is null)
        {
            return; // 缺宽高时写出的 JSON 游戏读不了，宁可不写
        }

        registry.SetBytes(key, StarRailResolution, Encoding.UTF8.GetBytes(node.ToJsonString() + "\0"));
    }
}

public enum GameServer
{
    /// <summary>认不出（启动器没有登记这个安装）。</summary>
    Unknown,

    /// <summary>国服（含 B 服）。</summary>
    Cn,

    /// <summary>国际服。</summary>
    Global,
}

/// <summary>
/// 现场读取米哈游启动器（HYP）在 HKCU 里登记的各游戏安装路径（<c>GameInstallPath</c>），
/// 看这份 EXE 在哪个服务器的安装目录下。做法同 Starward（它按服务器标识读注册表里的路径）。
/// </summary>
public static class InstalledServerLocator
{
    private static readonly string[] HypRoots = [@"Software\miHoYo\HYP", @"Software\Cognosphere\HYP"];

    public static GameServer Resolve(GameType game, string executablePath, IGameRegistry? registry)
    {
        if (registry is null || string.IsNullOrWhiteSpace(executablePath))
        {
            return GameServer.Unknown;
        }

        var prefix = game switch
        {
            GameType.Genshin => "hk4e_",
            GameType.StarRail => "hkrpg_",
            _ => "nap_",
        };
        var exeDirectory = Normalize(Path.GetDirectoryName(executablePath));
        var matched = new HashSet<GameServer>();
        foreach (var root in HypRoots)
        {
            Walk(registry, root, depth: 0, key =>
            {
                var name = key[(key.LastIndexOf('\\') + 1)..];
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var installPath = Normalize(registry.GetString(key, "GameInstallPath"));
                if (installPath.Length > 0 && IsSameOrUnder(exeDirectory, installPath))
                {
                    matched.Add(name.EndsWith("global", StringComparison.OrdinalIgnoreCase) ? GameServer.Global : GameServer.Cn);
                }
            });
        }

        // 只有恰好认出一个服务器才采用；两个都命中（极少见）或都没命中都回到“都候选”。
        return matched.Count == 1 ? matched.Single() : GameServer.Unknown;
    }

    private static void Walk(IGameRegistry registry, string key, int depth, Action<string> visit)
    {
        if (depth > 6)
        {
            return;
        }

        foreach (var child in registry.GetSubKeyNames(key))
        {
            var childKey = key + "\\" + child;
            visit(childKey);
            Walk(registry, childKey, depth + 1, visit);
        }
    }

    private static string Normalize(string? path) =>
        string.IsNullOrWhiteSpace(path) ? string.Empty : path.Replace('/', '\\').TrimEnd('\\');

    private static bool IsSameOrUnder(string directory, string root) =>
        directory.Equals(root, StringComparison.OrdinalIgnoreCase)
        || directory.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 游戏注册表值的双快照备份：启动前记下原值（<see cref="Entries"/> / before），写入覆盖值后记下写入值（<see cref="AfterEntries"/> / after）。
/// 游戏退出后按 <c>before / after / live</c> 三方比对逐项恢复，保留运行期间用户的手动修改；
/// 若写入中断未记录 <see cref="AfterEntries"/>，恢复时整块回滚 <see cref="Entries"/>。
/// </summary>
public sealed class GameRegistryBackup
{
    public sealed record Entry(string Key, string Name, string Kind, string? Value);

    private sealed class SlotComparer : IEqualityComparer<(string Key, string Name)>
    {
        public static readonly SlotComparer Instance = new();

        public bool Equals((string Key, string Name) x, (string Key, string Name) y) =>
            string.Equals(x.Key, y.Key, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Key, string Name) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }

    public List<Entry> Entries { get; set; } = [];

    public List<Entry>? AfterEntries { get; set; }

    public string? SessionId { get; set; }

    public long Generation { get; set; }

    public bool IsEmpty => Entries.Count == 0;

    public void Capture(IGameRegistry registry, string key, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            Entries.Add(ReadEntry(registry, key, name));
        }
    }

    public void CaptureAfter(IGameRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        AfterEntries = Entries
            .Select(e => (e.Key, e.Name))
            .Distinct(SlotComparer.Instance)
            .Select(slot => ReadEntry(registry, slot.Key, slot.Name))
            .ToList();
    }

    public void Restore(IGameRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        // 未记录 after 快照（写入中途崩溃或旧版备份）：整块回滚 before。
        if (AfterEntries is null)
        {
            foreach (var entry in Entries)
            {
                ApplyEntry(registry, entry);
            }

            return;
        }

        var beforeMap = Index(Entries);
        var afterMap = Index(AfterEntries);

        foreach (var slot in afterMap.Keys.Union(beforeMap.Keys, SlotComparer.Instance))
        {
            var before = beforeMap.GetValueOrDefault(slot) ?? new Entry(slot.Key, slot.Name, "absent", null);
            var after = afterMap.GetValueOrDefault(slot) ?? new Entry(slot.Key, slot.Name, "absent", null);
            RestoreOne(registry, before, after);
        }
    }

    private static Dictionary<(string Key, string Name), Entry> Index(List<Entry> entries)
    {
        var map = new Dictionary<(string Key, string Name), Entry>(entries.Count, SlotComparer.Instance);
        foreach (var entry in entries)
        {
            map[(entry.Key, entry.Name)] = entry;
        }

        return map;
    }

    private static void RestoreOne(IGameRegistry registry, Entry before, Entry after)
    {
        if (EntriesEqual(before, after))
        {
            return;
        }

        var live = ReadEntry(registry, after.Key, after.Name);

        if (before.Kind == "absent")
        {
            if (EntriesEqual(live, after))
            {
                registry.DeleteValue(after.Key, after.Name);
            }

            return;
        }

        if (after.Kind == "absent")
        {
            if (live.Kind == "absent")
            {
                ApplyEntry(registry, before);
            }

            return;
        }

        if (EntriesEqual(live, after))
        {
            ApplyEntry(registry, before);
            return;
        }

        // 游戏运行期间改写过的 JSON 打包值（二进制或字符串）：逐字段/逐项执行三方比对。
        if (live.Kind is "bytes" or "string"
            && TryExtractText(before, out var beforeText, out _)
            && TryExtractText(after, out var afterText, out _)
            && TryExtractText(live, out var liveText, out var liveHasNullTerminator)
            && JsonThreeWayReconciler.TryReconcileText(beforeText, afterText, liveText, out var reconciledText, out var changed)
            && changed)
        {
            if (live.Kind == "string")
            {
                registry.SetString(live.Key, live.Name, reconciledText);
            }
            else
            {
                registry.SetBytes(live.Key, live.Name, Encoding.UTF8.GetBytes(liveHasNullTerminator ? reconciledText + "\0" : reconciledText));
            }
        }
    }

    private static Entry ReadEntry(IGameRegistry registry, string key, string name)
    {
        if (registry.GetDword(key, name) is { } dword)
        {
            return new Entry(key, name, "dword", dword.ToString(CultureInfo.InvariantCulture));
        }

        if (registry.GetBytes(key, name) is { } bytes)
        {
            return new Entry(key, name, "bytes", Convert.ToBase64String(bytes));
        }

        if (registry.GetString(key, name) is { } text)
        {
            return new Entry(key, name, "string", text);
        }

        return new Entry(key, name, "absent", null);
    }

    private static void ApplyEntry(IGameRegistry registry, Entry entry)
    {
        switch (entry.Kind)
        {
            case "dword" when int.TryParse(entry.Value, CultureInfo.InvariantCulture, out var dword):
                registry.SetDword(entry.Key, entry.Name, dword);
                break;
            case "bytes" when entry.Value is not null:
                registry.SetBytes(entry.Key, entry.Name, Convert.FromBase64String(entry.Value));
                break;
            case "string" when entry.Value is not null:
                registry.SetString(entry.Key, entry.Name, entry.Value);
                break;
            case "absent":
                registry.DeleteValue(entry.Key, entry.Name);
                break;
        }
    }

    private static bool EntriesEqual(Entry left, Entry right) =>
        string.Equals(left.Kind, right.Kind, StringComparison.Ordinal)
        && string.Equals(left.Value, right.Value, StringComparison.Ordinal);

    private static bool TryExtractText(Entry entry, out string text, out bool hasNullTerminator)
    {
        hasNullTerminator = false;
        if (entry.Kind == "string" && entry.Value is not null)
        {
            text = entry.Value.TrimEnd('\0');
            return true;
        }

        if (entry.Kind == "bytes" && entry.Value is not null)
        {
            try
            {
                var bytes = Convert.FromBase64String(entry.Value);
                hasNullTerminator = bytes.Length > 0 && bytes[^1] == 0;
                text = Encoding.UTF8.GetString(bytes).TrimEnd('\0');
                return true;
            }
            catch (FormatException)
            {
                // 非法 Base64
            }
        }

        text = string.Empty;
        return false;
    }

    public string ToJson() => JsonSerializer.Serialize(this);

    public static GameRegistryBackup? FromJson(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<GameRegistryBackup>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
