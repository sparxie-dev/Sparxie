using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sparxie.Contracts.Models;
using Sparxie.Infrastructure.Configuration;
using Sparxie.Infrastructure.Processes;

namespace Sparxie.Infrastructure.Zzz;

public enum ZzzLayoutMatchKind
{
    None,
    ExactResolution,
    AspectRatio,
}

public sealed record ZzzLayoutPreset(
    int Width,
    int Height,
    string? SourceUid,
    DateTimeOffset UpdatedAtUtc,
    string FilePath,
    ZzzMobileLayoutPackage Package)
{
    public string ResolutionKey => $"{Width}x{Height}";

    public string ResolutionText => $"{Width}×{Height}";

    public string AspectRatioLabel => ZzzMobileLayoutLibrary.FormatAspectRatio(Width, Height);

    public string Detail => string.IsNullOrEmpty(SourceUid)
        ? $"{AspectRatioLabel} · {UpdatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}"
        : $"{AspectRatioLabel} · UID {SourceUid} · {UpdatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
}

public sealed record ZzzLayoutMatch(ZzzLayoutMatchKind Kind, ZzzLayoutPreset? Preset)
{
    public static readonly ZzzLayoutMatch None = new(ZzzLayoutMatchKind.None, null);
}

public sealed record ZzzAccountBaseline(
    string Uid,
    string FilePath,
    string? CanonicalLayout,
    DateTime LastWriteTimeUtc);

public sealed record ZzzLayoutLaunchSnapshot(
    int Width,
    int Height,
    string? MatchedResolutionKey,
    IReadOnlyDictionary<string, ZzzAccountBaseline> Baselines,
    int AppliedAccountCount = 0);

public sealed record ZzzLayoutCaptureResult(
    bool Captured,
    string? SourceUid,
    ZzzLayoutPreset? SavedPreset,
    bool FromInitialSeed)
{
    public static readonly ZzzLayoutCaptureResult None = new(false, null, null, false);
}

/// <summary>
/// 跨配置共享的绝区零移动端布局库（&lt;DataRoot&gt;\zzz-layouts\&lt;W&gt;x&lt;H&gt;.json）：
/// 按目标分辨率（或同宽高比回退）在启动前自动合并写入 USD_&lt;uid&gt;.bin，退出后自动捕获布局改动。
/// 单个预设文件兼容 <see cref="ZzzMobileLayoutService.ExportFormatId"/>，可直接导出、分享或手动导入。
/// </summary>
public sealed class ZzzMobileLayoutLibrary
{
    public const double AspectRatioTolerance = 0.015;

    private static readonly (string Label, double Ratio)[] NamedAspectRatios =
    [
        ("16:9", 16.0 / 9.0),
        ("16:10", 16.0 / 10.0),
        ("21:9", 21.0 / 9.0),
        ("21:9", 64.0 / 27.0),
        ("21:9", 43.0 / 18.0),
        ("32:9", 32.0 / 9.0),
        ("4:3", 4.0 / 3.0),
        ("3:2", 3.0 / 2.0),
        ("5:4", 5.0 / 4.0),
        ("20:9", 20.0 / 9.0),
        ("19.5:9", 19.5 / 9.0),
        ("19:9", 19.0 / 9.0),
        ("18:9", 18.0 / 9.0),
    ];

    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;

    public ZzzMobileLayoutLibrary(string directory, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        DirectoryPath = directory;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string DirectoryPath { get; }

    /// <summary>布局库内容发生新增、更新或删除后触发（在锁外回调）。</summary>
    public event Action? Changed;

    /// <summary>
    /// 按与 <see cref="LaunchArguments.Build(LaunchSettings?, GameType?)"/> 一致的优先级解析绝区零实际生效的目标分辨率：
    /// 1) 附加参数中的 -screen-width / -screen-height；
    /// 2) LaunchSettings 覆盖值（经 EffectiveLaunch 补齐默认值）；
    /// 3) 当前主显示器物理像素分辨率（EnumDisplaySettingsW，不受进程 DPI 感知影响）。
    /// </summary>
    public static (int Width, int Height) ResolveTargetResolution(
        GameProfile? profile,
        Func<(int Width, int Height)>? getPrimaryDisplaySize = null) =>
        ResolveTargetResolution(profile?.Launch, getPrimaryDisplaySize);

    public static (int Width, int Height) ResolveTargetResolution(
        LaunchSettings? launch,
        Func<(int Width, int Height)>? getPrimaryDisplaySize = null)
    {
        var (width, height) = ParseExtraScreenDimensions(launch?.ExtraArguments);

        if ((width is null || height is null)
            && launch is not null
            && (launch.Width is not null || launch.Height is not null || launch.Fullscreen is not null))
        {
            var effective = GameRegistrySettings.EffectiveLaunch(launch);
            if (effective.Width is > 0)
            {
                width ??= effective.Width;
            }

            if (effective.Height is > 0)
            {
                height ??= effective.Height;
            }
        }

        if (width is null || height is null)
        {
            var display = (getPrimaryDisplaySize ?? GetPrimaryDisplayPhysicalSize)();
            width ??= display.Width > 0 ? display.Width : 1920;
            height ??= display.Height > 0 ? display.Height : 1080;
        }

        return (width.Value, height.Value);
    }

    public static string FormatAspectRatio(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return string.Empty;
        }

        var ratio = (double)width / height;
        foreach (var (label, candidate) in NamedAspectRatios)
        {
            if (IsRatioWithinTolerance(ratio, candidate))
            {
                return label;
            }
        }

        var gcd = Gcd(width, height);
        var rw = width / gcd;
        var rh = height / gcd;
        return rw <= 32 && rh <= 32
            ? $"{rw}:{rh}"
            : $"{ratio.ToString("0.##", CultureInfo.InvariantCulture)}:1";
    }

    public static bool IsSameAspectRatio(int widthA, int heightA, int widthB, int heightB)
    {
        if (widthA <= 0 || heightA <= 0 || widthB <= 0 || heightB <= 0)
        {
            return false;
        }

        return IsRatioWithinTolerance((double)widthA / heightA, (double)widthB / heightB);
    }

    public IReadOnlyList<ZzzLayoutPreset> ListPresets()
    {
        lock (_gate)
        {
            return LoadPresetsLocked();
        }
    }

    public ZzzLayoutMatch FindBestMatch(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return ZzzLayoutMatch.None;
        }

        var presets = ListPresets();
        foreach (var preset in presets)
        {
            if (preset.Width == width && preset.Height == height)
            {
                return new ZzzLayoutMatch(ZzzLayoutMatchKind.ExactResolution, preset);
            }
        }

        var ratioMatch = presets
            .Where(preset => IsSameAspectRatio(preset.Width, preset.Height, width, height))
            .OrderBy(preset => Math.Abs(preset.Width - width))
            .ThenByDescending(preset => preset.UpdatedAtUtc)
            .FirstOrDefault();

        return ratioMatch is not null
            ? new ZzzLayoutMatch(ZzzLayoutMatchKind.AspectRatio, ratioMatch)
            : ZzzLayoutMatch.None;
    }

    /// <summary>
    /// 启动前按目标分辨率/比例匹配预设并仅对内容有差异的 USD_&lt;uid&gt;.bin 合并写入（保留其余账号数据并自动备份），
    /// 返回启动基线供游戏退出后比对捕获。
    /// </summary>
    public ZzzLayoutLaunchSnapshot PrepareForLaunch(string executableOrGamePath, int width, int height)
    {
        var match = FindBestMatch(width, height);
        var targetCanonical = match.Preset is not null
            ? ZzzMobileLayoutService.CanonicalizeLayout(match.Preset.Package.Layout)
            : null;

        var accounts = ZzzMobileLayoutService.DiscoverAccountFiles(executableOrGamePath);
        var baselines = new Dictionary<string, ZzzAccountBaseline>(StringComparer.Ordinal);
        var appliedCount = 0;

        foreach (var account in accounts)
        {
            try
            {
                var existing = ZzzMobileLayoutService.TryReadLayoutPackage(account.FilePath);
                var currentCanonical = existing is not null
                    ? ZzzMobileLayoutService.CanonicalizeLayout(existing.Layout)
                    : null;

                if (match.Preset is not null && !string.Equals(currentCanonical, targetCanonical, StringComparison.Ordinal))
                {
                    ZzzMobileLayoutService.ApplyLayoutPackage(account.FilePath, match.Preset.Package, createBackup: true);
                    appliedCount++;
                    baselines[account.Uid] = new ZzzAccountBaseline(
                        account.Uid,
                        account.FilePath,
                        targetCanonical,
                        File.GetLastWriteTimeUtc(account.FilePath));
                }
                else
                {
                    baselines[account.Uid] = new ZzzAccountBaseline(
                        account.Uid,
                        account.FilePath,
                        currentCanonical,
                        account.LastWriteTimeUtc);
                }
            }
            catch (InvalidDataException)
            {
                // 跳过损坏的单账号文件，不影响其余账号的同步。
            }
        }

        return new ZzzLayoutLaunchSnapshot(
            width,
            height,
            match.Preset?.ResolutionKey,
            baselines,
            appliedCount);
    }

    /// <summary>
    /// 游戏正常退出后比对 LocalStorage 内所有 USD_&lt;uid&gt;.bin：
    /// 优先捕获 9 个布局键实质改动（或本局新建且含布局键）的最新账号；
    /// 若启动前该分辨率无匹配预设且未编辑布局，则对本局实际游玩（mtime 推进且含布局键）的最新账号做首次自动入库。
    /// </summary>
    public ZzzLayoutCaptureResult CaptureAfterExit(string executableOrGamePath, ZzzLayoutLaunchSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var accounts = ZzzMobileLayoutService.DiscoverAccountFiles(executableOrGamePath);
        (string Uid, ZzzMobileLayoutPackage Package)? diffWinner = null;
        (string Uid, ZzzMobileLayoutPackage Package)? seedWinner = null;

        // DiscoverAccountFiles 已按 LastWriteTimeUtc DESC 排序，首个命中即为最新改动账号。
        foreach (var account in accounts)
        {
            var package = TryReadLayoutSafe(account.FilePath);
            if (package is null)
            {
                continue;
            }

            var canonical = ZzzMobileLayoutService.CanonicalizeLayout(package.Layout);
            if (!snapshot.Baselines.TryGetValue(account.Uid, out var baseline))
            {
                diffWinner ??= (account.Uid, package);
                break;
            }

            if (!string.Equals(canonical, baseline.CanonicalLayout, StringComparison.Ordinal))
            {
                diffWinner ??= (account.Uid, package);
                break;
            }

            if (snapshot.MatchedResolutionKey is null
                && seedWinner is null
                && account.LastWriteTimeUtc > baseline.LastWriteTimeUtc)
            {
                seedWinner = (account.Uid, package);
            }
        }

        if (diffWinner is { } changed)
        {
            var saved = SavePreset(snapshot.Width, snapshot.Height, changed.Package);
            return new ZzzLayoutCaptureResult(true, changed.Uid, saved, FromInitialSeed: false);
        }

        if (seedWinner is { } seeded)
        {
            var saved = SavePreset(snapshot.Width, snapshot.Height, seeded.Package);
            return new ZzzLayoutCaptureResult(true, seeded.Uid, saved, FromInitialSeed: true);
        }

        return ZzzLayoutCaptureResult.None;
    }

    public ZzzLayoutPreset SaveFromAccountFile(string usdFilePath, int width, int height)
    {
        var package = ZzzMobileLayoutService.TryReadLayoutPackage(usdFilePath)
            ?? throw new InvalidOperationException("该账号配置文件中尚未包含移动端自定义布局数据，请先在游戏内调整并保存一次移动端按键布局。");

        return SavePreset(width, height, package);
    }

    public ZzzMobileLayoutImportResult ApplyPresetToAccountFile(
        ZzzLayoutPreset preset,
        string usdFilePath,
        bool createBackup = true)
    {
        ArgumentNullException.ThrowIfNull(preset);
        return ZzzMobileLayoutService.ApplyLayoutPackage(usdFilePath, preset.Package, createBackup);
    }

    public void ExportPresetToFile(ZzzLayoutPreset preset, string destinationPath)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        if (Path.GetDirectoryName(destinationPath) is { Length: > 0 } outputDir)
        {
            Directory.CreateDirectory(outputDir);
        }

        var doc = BuildPresetDocument(preset.Width, preset.Height, preset.UpdatedAtUtc, preset.Package);
        AtomicFile.WriteAllTextAtomic(destinationPath, doc.ToJsonString(ZzzMobileLayoutService.PrettyExportOptions));
    }

    public bool DeletePreset(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        var deleted = false;
        lock (_gate)
        {
            var path = PresetFilePath(width, height);
            if (File.Exists(path))
            {
                File.Delete(path);
                deleted = true;
            }

            if (Directory.Exists(DirectoryPath))
            {
                foreach (var filePath in Directory.EnumerateFiles(DirectoryPath, "*.json", SearchOption.TopDirectoryOnly))
                {
                    if (TryLoadPresetFile(filePath) is { } preset && preset.Width == width && preset.Height == height)
                    {
                        File.Delete(filePath);
                        deleted = true;
                    }
                }
            }
        }

        if (deleted)
        {
            Changed?.Invoke();
        }

        return deleted;
    }

    private ZzzLayoutPreset SavePreset(int width, int height, ZzzMobileLayoutPackage package)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "分辨率宽高必须大于 0。");
        }

        if (package.Layout.Count == 0)
        {
            throw new InvalidDataException("布局包中没有任何可保存的布局键。");
        }

        ZzzLayoutPreset saved;
        lock (_gate)
        {
            Directory.CreateDirectory(DirectoryPath);
            var now = _timeProvider.GetUtcNow();
            var path = PresetFilePath(width, height);
            var clonedLayout = (JsonObject)package.Layout.DeepClone();
            var normalizedPackage = new ZzzMobileLayoutPackage(package.SourceUid, clonedLayout, ReplaceMissingKeys: true);
            var doc = BuildPresetDocument(width, height, now, normalizedPackage);
            AtomicFile.WriteAllTextAtomic(path, doc.ToJsonString(ZzzMobileLayoutService.PrettyExportOptions));
            saved = new ZzzLayoutPreset(width, height, normalizedPackage.SourceUid, now, path, normalizedPackage);
        }

        Changed?.Invoke();
        return saved;
    }

    private IReadOnlyList<ZzzLayoutPreset> LoadPresetsLocked()
    {
        if (!Directory.Exists(DirectoryPath))
        {
            return [];
        }

        var byResolution = new Dictionary<(int Width, int Height), ZzzLayoutPreset>();
        foreach (var filePath in Directory.EnumerateFiles(DirectoryPath, "*.json", SearchOption.TopDirectoryOnly))
        {
            var preset = TryLoadPresetFile(filePath);
            if (preset is null)
            {
                continue;
            }

            var key = (preset.Width, preset.Height);
            if (!byResolution.TryGetValue(key, out var existing) || preset.UpdatedAtUtc > existing.UpdatedAtUtc)
            {
                byResolution[key] = preset;
            }
        }

        return byResolution.Values
            .OrderByDescending(p => p.Width)
            .ThenByDescending(p => p.Height)
            .ToList();
    }

    private static ZzzLayoutPreset? TryLoadPresetFile(string filePath)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(filePath)) is not JsonObject root)
            {
                return null;
            }

            var wrapped = root["layout"] as JsonObject;
            var layout = ZzzMobileLayoutService.ExtractLayoutKeys(wrapped ?? root);
            if (layout.Count == 0)
            {
                return null;
            }

            var width = OptionalPositiveInt(root, "width");
            var height = OptionalPositiveInt(root, "height");
            if (width is null || height is null)
            {
                var fromName = TryParseResolutionFileName(Path.GetFileNameWithoutExtension(filePath));
                if (fromName is null)
                {
                    return null;
                }

                width ??= fromName.Value.Width;
                height ??= fromName.Value.Height;
            }

            var sourceUid = wrapped is not null ? ZzzMobileLayoutService.OptionalString(root, "sourceUid") : null;
            var updatedAtUtc = OptionalDateTimeOffset(root, "updatedAtUtc")
                ?? new DateTimeOffset(File.GetLastWriteTimeUtc(filePath), TimeSpan.Zero);
            var format = wrapped is not null ? ZzzMobileLayoutService.OptionalString(root, "format") : null;
            var isFullSnapshot = wrapped is not null && string.Equals(format, ZzzMobileLayoutService.ExportFormatId, StringComparison.Ordinal);

            return new ZzzLayoutPreset(
                width.Value,
                height.Value,
                sourceUid,
                updatedAtUtc.ToUniversalTime(),
                filePath,
                new ZzzMobileLayoutPackage(sourceUid, layout, isFullSnapshot));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static JsonObject BuildPresetDocument(
        int width,
        int height,
        DateTimeOffset updatedAtUtc,
        ZzzMobileLayoutPackage package)
    {
        var doc = new JsonObject
        {
            ["format"] = ZzzMobileLayoutService.ExportFormatId,
            ["width"] = width,
            ["height"] = height,
            ["updatedAtUtc"] = updatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrEmpty(package.SourceUid))
        {
            doc["sourceUid"] = package.SourceUid;
        }

        doc["layout"] = package.Layout.DeepClone();
        return doc;
    }

    private string PresetFilePath(int width, int height) =>
        Path.Combine(DirectoryPath, $"{width}x{height}.json");

    private static ZzzMobileLayoutPackage? TryReadLayoutSafe(string usdFilePath)
    {
        try
        {
            return ZzzMobileLayoutService.TryReadLayoutPackage(usdFilePath);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static (int? Width, int? Height) ParseExtraScreenDimensions(string? extraArguments)
    {
        if (string.IsNullOrWhiteSpace(extraArguments))
        {
            return (null, null);
        }

        int? width = null;
        int? height = null;
        var tokens = extraArguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length - 1; i++)
        {
            if (string.Equals(tokens[i], LaunchArguments.ScreenWidth, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(tokens[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var w)
                && w > 0)
            {
                width = w;
                i++;
            }
            else if (string.Equals(tokens[i], LaunchArguments.ScreenHeight, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(tokens[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
                && h > 0)
            {
                height = h;
                i++;
            }
        }

        return (width, height);
    }

    private static (int Width, int Height)? TryParseResolutionFileName(string name)
    {
        var sep = name.IndexOf("x", StringComparison.OrdinalIgnoreCase);
        if (sep <= 0 || sep >= name.Length - 1 || name.IndexOf("x", sep + 1, StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return null;
        }

        return int.TryParse(name[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
            && int.TryParse(name[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var height)
            && width > 0 && height > 0
            ? (width, height)
            : null;
    }

    private static int? OptionalPositiveInt(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<int>(out var n) && n > 0 ? n : null;

    private static DateTimeOffset? OptionalDateTimeOffset(JsonObject obj, string key) =>
        ZzzMobileLayoutService.OptionalString(obj, key) is { Length: > 0 } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto
            : null;

    private static bool IsRatioWithinTolerance(double ratioA, double ratioB) =>
        Math.Abs(ratioA - ratioB) / Math.Max(ratioA, ratioB) <= AspectRatioTolerance;

    private static int Gcd(int a, int b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return a;
    }

    /// <summary>直接从显示驱动读取主显示器当前物理像素尺寸，不受进程 DPI 感知模式影响。</summary>
    public static (int Width, int Height) GetPrimaryDisplayPhysicalSize()
    {
        if (!OperatingSystem.IsWindows())
        {
            return (1920, 1080);
        }

        var mode = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
        return EnumDisplaySettingsW(null, EnumCurrentSettings, ref mode)
            && mode.dmPelsWidth > 0 && mode.dmPelsHeight > 0
            ? ((int)mode.dmPelsWidth, (int)mode.dmPelsHeight)
            : (1920, 1080);
    }

    private const int EnumCurrentSettings = -1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }
}
