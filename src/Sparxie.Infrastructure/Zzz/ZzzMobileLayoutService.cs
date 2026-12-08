using System.Text.Json;
using System.Text.Json.Nodes;
using Sparxie.Infrastructure.Configuration;

namespace Sparxie.Infrastructure.Zzz;

/// <summary>
/// 绝区零移动端自定义布局（USD_&lt;uid&gt;.bin）的发现、导出与合并覆盖。
/// 仅读写指定的 9 个布局键，覆盖时保留同文件内其余账号本地数据，支持跨 UID / 跨设备导入。
/// </summary>
public static class ZzzMobileLayoutService
{
    public const string ExportFormatId = "sparxie-zzz-mobile-layout";

    public static readonly IReadOnlyList<string> LayoutKeys =
    [
        "MobileButtonSceneLayouts",
        "overrideMobileButtonPanels",
        "overrideMobileButtonPositions",
        "configMobileButtonGlobal_Bangboo",
        "configMobileButtonGlobal_Battle",
        "configMobileButtonGlobal_Hollow",
        "configMobileButtonGlobal_MainCity",
        "configMobileButtonGlobal_TriggerTPS",
        "configMobileButtons",
    ];

    private static readonly HashSet<string> LayoutKeySet = new(LayoutKeys, StringComparer.Ordinal);
    private static readonly JsonSerializerOptions PrettyExportOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions CompactUsdOptions = new() { WriteIndented = false };

    public static string? ResolveLocalStorageDirectory(string? executableOrGamePath)
    {
        if (string.IsNullOrWhiteSpace(executableOrGamePath))
        {
            return null;
        }

        var trimmed = executableOrGamePath.Trim();
        var gameDir = trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || File.Exists(trimmed)
            ? Path.GetDirectoryName(trimmed)
            : trimmed;

        return string.IsNullOrWhiteSpace(gameDir)
            ? null
            : Path.Combine(gameDir, "ZenlessZoneZero_Data", "Persistent", "LocalStorage");
    }

    /// <summary>扫描 LocalStorage 目录下的 USD_&lt;uid&gt;.bin，按最近修改时间倒序排列。</summary>
    public static IReadOnlyList<ZzzAccountStorageInfo> DiscoverAccountFiles(string? executableOrGamePath)
    {
        var dir = ResolveLocalStorageDirectory(executableOrGamePath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return [];
        }

        var accounts = new List<ZzzAccountStorageInfo>();
        foreach (var filePath in Directory.EnumerateFiles(dir, "USD_*.bin", SearchOption.TopDirectoryOnly))
        {
            if (TryExtractUid(Path.GetFileName(filePath), out var uid))
            {
                accounts.Add(new ZzzAccountStorageInfo(uid, filePath, File.GetLastWriteTimeUtc(filePath)));
            }
        }

        accounts.Sort(static (a, b) =>
        {
            var timeCmp = b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc);
            return timeCmp != 0 ? timeCmp : string.Compare(a.Uid, b.Uid, StringComparison.Ordinal);
        });
        return accounts;
    }

    /// <summary>从指定 USD_&lt;uid&gt;.bin 仅提取 9 个布局键并写出为 JSON 文件。</summary>
    public static ZzzMobileLayoutPackage ExportLayoutToFile(string usdFilePath, string outputJsonPath)
    {
        var root = ReadUsdJsonObject(usdFilePath);
        var layout = ExtractLayoutKeys(root);
        if (layout.Count == 0)
        {
            throw new InvalidOperationException("该账号配置文件中尚未包含移动端自定义布局数据，请先在游戏内调整并保存一次移动端按键布局。");
        }

        TryExtractUid(Path.GetFileName(usdFilePath), out var sourceUid);
        var doc = new JsonObject { ["format"] = ExportFormatId };
        if (!string.IsNullOrEmpty(sourceUid))
        {
            doc["sourceUid"] = sourceUid;
        }

        doc["layout"] = layout.DeepClone();
        if (Path.GetDirectoryName(outputJsonPath) is { Length: > 0 } outputDir)
        {
            Directory.CreateDirectory(outputDir);
        }

        AtomicFile.WriteAllTextAtomic(outputJsonPath, doc.ToJsonString(PrettyExportOptions));

        return new ZzzMobileLayoutPackage(
            SourceUid: string.IsNullOrEmpty(sourceUid) ? null : sourceUid,
            Layout: layout,
            ReplaceMissingKeys: true);
    }

    /// <summary>读取并校验布局 JSON；兼容本工具导出格式（含 layout 字段）与直接包含布局键的扁平 JSON。</summary>
    public static ZzzMobileLayoutPackage LoadLayoutPackage(string inputJsonPath)
    {
        if (!File.Exists(inputJsonPath))
        {
            throw new FileNotFoundException($"找不到布局配置文件：{inputJsonPath}", inputJsonPath);
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(File.ReadAllText(inputJsonPath));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"布局配置文件不是有效的 JSON：{ex.Message}", ex);
        }

        if (parsed is not JsonObject root)
        {
            throw new InvalidDataException("布局配置文件根节点必须是 JSON 对象。");
        }

        var wrapped = root["layout"] as JsonObject;
        var layout = ExtractLayoutKeys(wrapped ?? root);
        if (layout.Count == 0)
        {
            throw new InvalidDataException("导入文件中未找到任何有效的绝区零移动端自定义布局键。");
        }

        var format = wrapped is not null ? OptionalString(root, "format") : null;
        var sourceUid = wrapped is not null ? OptionalString(root, "sourceUid") : null;
        var isFullSnapshot = wrapped is not null && string.Equals(format, ExportFormatId, StringComparison.Ordinal);

        return new ZzzMobileLayoutPackage(sourceUid, layout, isFullSnapshot);
    }

    public static ZzzMobileLayoutImportResult ImportLayoutFromFile(
        string usdFilePath,
        string inputJsonPath,
        bool createBackup = true) =>
        ApplyLayoutPackage(usdFilePath, LoadLayoutPackage(inputJsonPath), createBackup);

    /// <summary>合并覆盖目标 USD_&lt;uid&gt;.bin 的 9 个布局键，其余账号本地数据保持不变。</summary>
    public static ZzzMobileLayoutImportResult ApplyLayoutPackage(
        string usdFilePath,
        ZzzMobileLayoutPackage package,
        bool createBackup = true)
    {
        if (package.Layout.Count == 0)
        {
            throw new InvalidDataException("布局包中没有任何可导入的布局键。");
        }

        var targetRoot = ReadUsdJsonObject(usdFilePath);

        string? backupPath = null;
        if (createBackup)
        {
            backupPath = $"{usdFilePath}.sparxie.bak";
            File.Copy(usdFilePath, backupPath, overwrite: true);
        }

        var replacedKeys = new List<string>();
        var removedCount = 0;

        foreach (var key in LayoutKeys)
        {
            if (package.Layout.TryGetPropertyValue(key, out var incoming))
            {
                targetRoot[key] = incoming?.DeepClone();
                replacedKeys.Add(key);
            }
            else if (package.ReplaceMissingKeys && targetRoot.Remove(key))
            {
                // 完整导出快照中缺席的布局键一并清掉，避免与目标账号旧布局混拼。
                removedCount++;
            }
        }

        var preservedOtherCount = targetRoot.Count(kvp => !LayoutKeySet.Contains(kvp.Key));
        // 使用默认转义（纯 ASCII \uXXXX）确保与 Unity BinaryFormatter 解码完全兼容。
        SleepyCodec.WriteString(usdFilePath, targetRoot.ToJsonString(CompactUsdOptions));

        TryExtractUid(Path.GetFileName(usdFilePath), out var targetUid);
        return new ZzzMobileLayoutImportResult(
            targetUid,
            usdFilePath,
            backupPath,
            replacedKeys,
            removedCount,
            preservedOtherCount);
    }

    private static JsonObject ExtractLayoutKeys(JsonObject source)
    {
        var layout = new JsonObject();
        foreach (var key in LayoutKeys)
        {
            if (source.TryGetPropertyValue(key, out var value))
            {
                layout[key] = value?.DeepClone();
            }
        }

        return layout;
    }

    private static JsonObject ReadUsdJsonObject(string usdFilePath)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(SleepyCodec.ReadString(usdFilePath));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"解码后的账号配置不是有效的 JSON：{ex.Message}", ex);
        }

        return parsed as JsonObject ?? throw new InvalidDataException("解码后的账号配置根节点不是 JSON 对象。");
    }

    private static string? OptionalString(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool TryExtractUid(string fileName, out string uid)
    {
        uid = string.Empty;
        if (!fileName.StartsWith("USD_", StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var candidate = fileName[4..^4];
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        uid = candidate;
        return true;
    }
}

public sealed record ZzzAccountStorageInfo(
    string Uid,
    string FilePath,
    DateTime LastWriteTimeUtc)
{
    public string DisplayName => $"UID {Uid} · {LastWriteTimeUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
}

public sealed record ZzzMobileLayoutPackage(
    string? SourceUid,
    JsonObject Layout,
    bool ReplaceMissingKeys);

public sealed record ZzzMobileLayoutImportResult(
    string TargetUid,
    string TargetFilePath,
    string? BackupFilePath,
    IReadOnlyList<string> ReplacedKeys,
    int RemovedKeyCount,
    int PreservedOtherKeyCount);
