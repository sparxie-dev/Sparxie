using Sparxie.Desktop.Services;
using Sparxie.Infrastructure.Configuration;
using Sparxie.Infrastructure.Plugins;

namespace Sparxie.Desktop.ViewModels;

public enum DesktopPage
{
    Home,
    Profiles,
    PluginMarket,
}

public sealed class MainWindowViewModel : ObservableObject
{
    private readonly SettingsPanelState _settingsPanel;
    private DesktopPage _currentPage = DesktopPage.Home;

    public MainWindowViewModel(
        HomeViewModel home,
        ProfileManagerViewModel profiles,
        SettingsViewModel settings,
        SettingsPanelState settingsPanel,
        PluginMarketViewModel? pluginMarket = null)
    {
        Home = home;
        Profiles = profiles;
        Settings = settings;
        PluginMarket = pluginMarket ?? CreateDefaultPluginMarket(settings);
        Settings.Saved += Home.NotifyDebugModeChanged;
        Settings.Saved += Home.NotifyBackgroundPreferencesChanged;
        Settings.Saved += Profiles.NotifyPreferencesChanged;
        Profiles.PreferencesChanged += Settings.NotifyPreferencesChanged;
        Settings.Plugins.Changed += OnPluginsChanged;
        _settingsPanel = settingsPanel;
        _settingsPanel.Changed += OnSettingsPanelChanged;
        ShowHomeCommand = new RelayCommand(ShowHome);
        ShowProfilesCommand = new RelayCommand(ShowProfiles);
        ShowPluginMarketCommand = new RelayCommand(ShowPluginMarket);
        ToggleSettingsCommand = new RelayCommand(_settingsPanel.Toggle);
        CloseSettingsCommand = new RelayCommand(_settingsPanel.Close);
    }

    public HomeViewModel Home { get; }

    public ProfileManagerViewModel Profiles { get; }

    public SettingsViewModel Settings { get; }

    public PluginMarketViewModel PluginMarket { get; }

    public RelayCommand ShowHomeCommand { get; }

    public RelayCommand ShowProfilesCommand { get; }

    public RelayCommand ShowPluginMarketCommand { get; }

    public RelayCommand ToggleSettingsCommand { get; }

    public RelayCommand CloseSettingsCommand { get; }

    public DesktopPage CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (!SetProperty(ref _currentPage, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsHomeVisible));
            OnPropertyChanged(nameof(IsProfilesVisible));
            OnPropertyChanged(nameof(IsPluginMarketVisible));
            OnPropertyChanged(nameof(IsHomeChromeVisible));
        }
    }

    public bool IsHomeVisible => CurrentPage == DesktopPage.Home;

    public bool IsProfilesVisible => CurrentPage == DesktopPage.Profiles;

    public bool IsPluginMarketVisible => CurrentPage == DesktopPage.PluginMarket;

    /// <summary>主页专属控件（游戏标签、Profile/启动按钮）的可见性：仅主页且设置抽屉关闭时显示。</summary>
    public bool IsHomeChromeVisible => CurrentPage == DesktopPage.Home && !_settingsPanel.IsOpen;

    public bool IsSettingsOpen => _settingsPanel.IsOpen;

    /// <summary>处理外部 sparxie:// 协议：open 保持当前页面仅聚焦窗口；其余动作先收起设置抽屉并回到主页。</summary>
    public Task<UrlProtocolOutcome> HandleExternalUriAsync(string rawUri)
    {
        if (UrlProtocol.TryParse(rawUri, out var command, out _) && command!.Action == UrlProtocolAction.Open)
        {
            return Task.FromResult(UrlProtocolOutcome.Opened);
        }

        _settingsPanel.Close();
        if (CurrentPage != DesktopPage.Home)
        {
            ShowHome();
        }

        return Home.HandleExternalUriAsync(rawUri);
    }

    private void ShowHome()
    {
        Profiles.Refresh();
        Home.Refresh();
        CurrentPage = DesktopPage.Home;
    }

    /// <summary>插件被启用/停用/删除：重新读取可用游戏列表；有变化就刷新主页（游戏标签、当前游戏、配置列表）。</summary>
    private void OnPluginsChanged()
    {
        if (GameDirectory.Reload())
        {
            Home.Refresh();
        }
    }

    private void ShowProfiles()
    {
        _settingsPanel.Close();
        Profiles.SetScope(Home.SelectedGame);
        CurrentPage = DesktopPage.Profiles;
    }

    private void ShowPluginMarket()
    {
        _settingsPanel.Close();
        CurrentPage = DesktopPage.PluginMarket;
        PluginMarket.EnsureLoaded();
    }

    private void OnSettingsPanelChanged()
    {
        OnPropertyChanged(nameof(IsSettingsOpen));
        OnPropertyChanged(nameof(IsHomeChromeVisible));
    }

    private static PluginMarketViewModel CreateDefaultPluginMarket(SettingsViewModel settings)
    {
        var dataRoot = AppDataDirectory.Resolve();
        return new PluginMarketViewModel(
            new PluginRegistryClient(dataRoot, log: msg => DesktopLog.Write(msg)),
            new PluginCatalog(CombinedGameCatalog.PluginsDirectory, new PluginTrustStore(CombinedGameCatalog.TrustFilePath)),
            settings.Plugins,
            dataRoot);
    }
}
