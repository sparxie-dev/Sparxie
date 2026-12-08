using System.Diagnostics;
using System.Reflection;
using Sparxie.Desktop.Services;
using Sparxie.Infrastructure.Configuration;
using Sparxie.Infrastructure.Diagnostics;
using Sparxie.Infrastructure.Plugins;
using Sparxie.Infrastructure.Update;

namespace Sparxie.Desktop.ViewModels;

/// <summary>应用设置：所有项改动即保存（没有保存按钮）。</summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly DesktopDataService _data;
    private readonly UpdateCoordinator _updateCoordinator;
    private readonly UrlProtocolRegistrar _urlProtocol;
    private int _closeBehaviorIndex;
    private int _afterLaunchIndex;
    private bool _enableStarwardPlaytime;
    private bool _autoSyncZzzMobileLayout;
    private bool _debugMode;
    private bool _enableUrlProtocol;
    private string _urlProtocolMessage = string.Empty;
    private int _themeIndex;
    private string? _customBackgroundPath;
    private bool _useSingleBackground;
    private bool _autoCheckUpdate;
    private int _updateChannelIndex;
    private int _updateSourceIndex;
    private bool _isCheckingUpdate;
    private string _updateStatusText = string.Empty;
    private bool _loading;
    private string _toolMessage = string.Empty;

    public SettingsViewModel(
        DesktopDataService data,
        UpdateCoordinator? updateCoordinator = null,
        UrlProtocolRegistrar? urlProtocol = null)
    {
        _data = data;
        _updateCoordinator = updateCoordinator ?? new UpdateCoordinator(data);
        _urlProtocol = urlProtocol ?? new UrlProtocolRegistrar();
        _closeBehaviorIndex = (int)data.Preferences.ResolveCloseBehavior();
        _afterLaunchIndex = data.Preferences.ResolveAfterLaunch() == AfterLaunchBehavior.Minimize ? 1 : 0;
        _enableStarwardPlaytime = data.Preferences.EnableStarwardPlaytime;
        _autoSyncZzzMobileLayout = data.Preferences.AutoSyncZzzMobileLayout;
        _debugMode = data.Preferences.DebugMode;
        _enableUrlProtocol = data.Preferences.EnableUrlProtocol;
        _themeIndex = ThemeNames.IndexOf(data.Preferences.Theme);
        _customBackgroundPath = NormalizeOptionalPath(data.Preferences.CustomBackgroundPath);
        _useSingleBackground = data.Preferences.UseSingleBackground;
        _autoCheckUpdate = _updateCoordinator.AutoCheckUpdate;
        _updateChannelIndex = _updateCoordinator.CurrentChannel == UpdateChannel.Preview ? 1 : 0;
        _updateSourceIndex = (int)_updateCoordinator.CurrentSource;
        ResetCustomBackgroundCommand = new RelayCommand(() => CustomBackgroundPath = null, () => HasCustomBackground);
        OpenDataFolderCommand = new RelayCommand(() => OpenFolder(AppPaths.DataRoot));
        OpenLogsFolderCommand = new RelayCommand(() => OpenFolder(AppPaths.LogsDirectory));
        OpenInstallFolderCommand = new RelayCommand(() => OpenFolder(AppContext.BaseDirectory));
        ExportDiagnosticsCommand = new RelayCommand(ExportDiagnostics);
        CheckUpdateCommand = new AsyncRelayCommand(CheckUpdateManualAsync, () => !IsCheckingUpdate);
        Plugins = new PluginsViewModel(
            new PluginCatalog(CombinedGameCatalog.PluginsDirectory, new PluginTrustStore(CombinedGameCatalog.TrustFilePath)),
            new PluginTrustStore(CombinedGameCatalog.TrustFilePath),
            AppDataDirectory.Resolve(),
            ForgetGame);
    }

    /// <summary>设置保存成功后触发，让主页、托盘等依赖偏好的部分刷新。</summary>
    public event Action? Saved;

    /// <summary>手动检查更新发现新版本时触发，由主窗口弹出 UpdateWindow。</summary>
    public event Action<UpdateCheckResult>? UpdateFound;

    /// <summary>第三方游戏插件管理（读 plugin.json，不加载插件代码）。</summary>
    public PluginsViewModel Plugins { get; }

    public RelayCommand ResetCustomBackgroundCommand { get; }

    public RelayCommand OpenDataFolderCommand { get; }

    public RelayCommand OpenLogsFolderCommand { get; }

    public RelayCommand OpenInstallFolderCommand { get; }

    public RelayCommand ExportDiagnosticsCommand { get; }

    public AsyncRelayCommand CheckUpdateCommand { get; }

    /// <summary>0 = 询问，1 = 最小化到托盘，2 = 直接退出（与 <see cref="CloseBehavior"/> 一一对应）。</summary>
    public int CloseBehaviorIndex
    {
        get => _closeBehaviorIndex;
        set
        {
            if (value < 0 || value > 2)
            {
                return; // ComboBox 在重建时会回写 -1，忽略
            }

            if (SetProperty(ref _closeBehaviorIndex, value))
            {
                SaveNow();
            }
        }
    }

    public CloseBehavior CurrentCloseBehavior => (CloseBehavior)_closeBehaviorIndex;

    /// <summary>0 = 保持不变，1 = 游戏运行后最小化主窗口（与 <see cref="AfterLaunchBehavior"/> 对应）。</summary>
    public int AfterLaunchIndex
    {
        get => _afterLaunchIndex;
        set
        {
            if (value < 0 || value > 1)
            {
                return;
            }

            if (SetProperty(ref _afterLaunchIndex, value))
            {
                SaveNow();
            }
        }
    }

    public AfterLaunchBehavior CurrentAfterLaunch => _afterLaunchIndex == 1 ? AfterLaunchBehavior.Minimize : AfterLaunchBehavior.Keep;

    /// <summary>界面主题：0 跟随系统，1 浅色，2 深色（见 <see cref="ThemeNames"/>）。</summary>
    public int ThemeIndex
    {
        get => _themeIndex;
        set
        {
            if (value < 0 || value > 2)
            {
                return;
            }

            if (SetProperty(ref _themeIndex, value))
            {
                SaveNow();
            }
        }
    }

    public bool EnableStarwardPlaytime
    {
        get => _enableStarwardPlaytime;
        set
        {
            if (SetProperty(ref _enableStarwardPlaytime, value))
            {
                SaveNow();
            }
        }
    }

    public bool AutoSyncZzzMobileLayout
    {
        get => _autoSyncZzzMobileLayout;
        set
        {
            if (SetProperty(ref _autoSyncZzzMobileLayout, value))
            {
                SaveNow();
            }
        }
    }

    /// <summary>其他页面修改共享偏好后刷新本视图模型状态，不重复写盘。</summary>
    public void NotifyPreferencesChanged() =>
        SetProperty(ref _autoSyncZzzMobileLayout, _data.Preferences.AutoSyncZzzMobileLayout, nameof(AutoSyncZzzMobileLayout));

    public bool DebugMode
    {
        get => _debugMode;
        set
        {
            if (SetProperty(ref _debugMode, value))
            {
                SaveNow();
            }
        }
    }

    public bool EnableUrlProtocol
    {
        get => _enableUrlProtocol;
        set
        {
            if (_enableUrlProtocol == value)
            {
                return;
            }

            try
            {
                if (value)
                {
                    _urlProtocol.Register();
                }
                else
                {
                    _urlProtocol.Unregister();
                }

                UrlProtocolMessage = string.Empty;
                SetProperty(ref _enableUrlProtocol, value);
                SaveNow();
            }
            catch (Exception ex)
            {
                DesktopLog.Write(value ? "注册 sparxie:// 协议失败" : "取消注册 sparxie:// 协议失败", ex);
                UrlProtocolMessage = value ? $"注册协议失败：{ex.Message}" : $"取消注册失败：{ex.Message}";
                // WinUI ToggleSwitch 触发 setter 前已切到新值；补发通知让开关恢复原状态。
                OnPropertyChanged(nameof(EnableUrlProtocol));
            }
        }
    }

    public string UrlProtocolMessage
    {
        get => _urlProtocolMessage;
        private set
        {
            if (SetProperty(ref _urlProtocolMessage, value))
            {
                OnPropertyChanged(nameof(HasUrlProtocolMessage));
            }
        }
    }

    public bool HasUrlProtocolMessage => UrlProtocolMessage.Length > 0;

    public string? CustomBackgroundPath
    {
        get => _customBackgroundPath;
        set
        {
            var normalized = NormalizeOptionalPath(value);
            if (SetProperty(ref _customBackgroundPath, normalized))
            {
                OnPropertyChanged(nameof(HasCustomBackground));
                OnPropertyChanged(nameof(CustomBackgroundDisplayName));
                ResetCustomBackgroundCommand.NotifyCanExecuteChanged();
                SaveNow();
            }
        }
    }

    public bool HasCustomBackground => !string.IsNullOrWhiteSpace(_customBackgroundPath);

    public string CustomBackgroundDisplayName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_customBackgroundPath))
            {
                return string.Empty;
            }

            var name = Path.GetFileName(_customBackgroundPath) is { Length: > 0 } fileName
                ? fileName
                : _customBackgroundPath;

            return GameBackgroundService.TryCreateCustomBackground(_customBackgroundPath) is null
                ? $"{name}（文件不可用，已回退默认背景）"
                : name;
        }
    }

    public bool UseSingleBackground
    {
        get => _useSingleBackground;
        set
        {
            if (SetProperty(ref _useSingleBackground, value))
            {
                SaveNow();
            }
        }
    }

    private static string? NormalizeOptionalPath(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public string VersionText { get; } = "版本 " + (
        typeof(SettingsViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?.Split('+')[0] ?? "未知");

    public bool AutoCheckUpdate
    {
        get => _autoCheckUpdate;
        set
        {
            if (SetProperty(ref _autoCheckUpdate, value))
            {
                _updateCoordinator.AutoCheckUpdate = value;
            }
        }
    }

    /// <summary>0 = 稳定版，1 = 预览版。</summary>
    public int UpdateChannelIndex
    {
        get => _updateChannelIndex;
        set
        {
            if (value < 0 || value > 1) return;
            if (SetProperty(ref _updateChannelIndex, value))
            {
                _updateCoordinator.SetChannel(value == 1 ? UpdateChannel.Preview : UpdateChannel.Stable);
            }
        }
    }

    /// <summary>0 = 自动，1 = 官网，2 = jsDelivr，3 = GitHub。</summary>
    public int UpdateSourceIndex
    {
        get => _updateSourceIndex;
        set
        {
            if (value < 0 || value > 3) return;
            if (SetProperty(ref _updateSourceIndex, value))
            {
                _updateCoordinator.SetSource((UpdateSourcePreference)value);
            }
        }
    }

    public bool IsCheckingUpdate
    {
        get => _isCheckingUpdate;
        private set
        {
            if (SetProperty(ref _isCheckingUpdate, value))
            {
                CheckUpdateCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set
        {
            if (SetProperty(ref _updateStatusText, value))
            {
                OnPropertyChanged(nameof(HasUpdateStatus));
            }
        }
    }

    public bool HasUpdateStatus => UpdateStatusText.Length > 0;

    private async Task CheckUpdateManualAsync()
    {
        IsCheckingUpdate = true;
        UpdateStatusText = "正在检查更新…";
        try
        {
            var result = await _updateCoordinator.CheckForUpdateAsync(isManual: true).ConfigureAwait(true);
            if (result is null)
            {
                UpdateStatusText = string.Empty;
                return;
            }

            if (result.IsUpdateAvailable)
            {
                UpdateStatusText = $"发现新版本 {result.Manifest.Version}";
                UpdateFound?.Invoke(result);
            }
            else
            {
                UpdateStatusText = $"已是最新版本（{_updateCoordinator.CurrentVersion}）";
            }
        }
        catch (Exception ex)
        {
            DesktopLog.Write("手动检查更新失败", ex);
            UpdateStatusText = ex is AggregateException
                ? "检查更新失败：所有更新源均不可用，请检查网络。"
                : $"检查更新失败：{ex.Message}";
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    /// <summary>打开目录 / 导出诊断包的结果提示（成功给出位置，失败给出原因）。</summary>
    public string ToolMessage
    {
        get => _toolMessage;
        private set
        {
            if (SetProperty(ref _toolMessage, value))
            {
                OnPropertyChanged(nameof(HasToolMessage));
            }
        }
    }

    public bool HasToolMessage => ToolMessage.Length > 0;

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            ToolMessage = string.Empty;
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"打开目录失败：{path}", ex);
            ToolMessage = $"打开目录失败：{ex.Message}";
        }
    }

    /// <summary>导出脱敏诊断包（仅日志与环境信息，不含 config.json）到数据目录下的 diagnostics，并打开所在位置。</summary>
    private void ExportDiagnostics()
    {
        try
        {
            var target = Path.Combine(AppPaths.DataRoot, "diagnostics", $"diag-{DateTime.Now:yyyyMMdd-HHmmss}");
            DiagnosticExporter.Export(AppPaths.DataRoot, target);
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
            ToolMessage = "已导出脱敏诊断包";
        }
        catch (Exception ex)
        {
            DesktopLog.Write("导出诊断包失败", ex);
            ToolMessage = $"导出诊断包失败：{ex.Message}";
        }
    }

    /// <summary>插件被删除后，清掉偏好里记住的该游戏（配置本身保留，只是置灰）。</summary>
    private void ForgetGame(string gameId)
    {
        try
        {
            _data.Preferences.LastProfileByGame.Remove(gameId);
            if (_data.Preferences.SelectedGame == gameId)
            {
                _data.Preferences.SelectedGame = null;
            }

            _data.SavePreferences();
            Saved?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DesktopLog.Write("清理插件相关偏好失败", ex);
        }
    }

    private void SaveNow()
    {
        if (_loading)
        {
            return;
        }

        try
        {
            _data.Preferences.CloseAction = ((CloseBehavior)_closeBehaviorIndex).ToString();
            _data.Preferences.AfterLaunch = CurrentAfterLaunch.ToString();
            _data.Preferences.EnableStarwardPlaytime = _enableStarwardPlaytime;
            _data.Preferences.AutoSyncZzzMobileLayout = _autoSyncZzzMobileLayout;
            _data.Preferences.DebugMode = _debugMode;
            _data.Preferences.EnableUrlProtocol = _enableUrlProtocol;
            _data.Preferences.Theme = ThemeNames.FromIndex(_themeIndex);
            _data.Preferences.CustomBackgroundPath = _customBackgroundPath;
            _data.Preferences.UseSingleBackground = _useSingleBackground;
            _data.SavePreferences();
            Saved?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DesktopLog.Write("保存桌面偏好失败", ex);
        }
    }
}
