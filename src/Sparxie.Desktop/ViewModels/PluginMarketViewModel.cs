using System.Collections.ObjectModel;
using System.Diagnostics;
using Sparxie.Desktop.Services;
using Sparxie.Infrastructure.Plugins;
using Sparxie.Infrastructure.Processes;
using Sparxie.Infrastructure.Update;

namespace Sparxie.Desktop.ViewModels;

public enum PluginMarketTab
{
    Discover = 0,
    Installed = 1,
}

/// <summary>插件市场里的单个插件条目：合并远端索引信息与本地扫描状态。</summary>
public sealed class PluginMarketItemViewModel : ObservableObject
{
    private readonly PluginMarketViewModel _owner;
    private bool _isSelected;
    private bool _isBusy;
    private double _progressPercent;
    private bool _isProgressIndeterminate;
    private string _progressText = string.Empty;
    private string _notice;
    private string _error;

    public PluginMarketItemViewModel(
        PluginMarketViewModel owner,
        PluginRegistryEntry? remote,
        PluginEntry? local,
        PluginMarketState? state,
        string? notice = null,
        string? error = null)
    {
        _owner = owner;
        Remote = remote;
        Local = local;
        _notice = notice ?? string.Empty;
        _error = error ?? string.Empty;

        Id = remote?.Id ?? local!.Id;
        DisplayName = ResolveDisplayName(remote, local);
        Summary = ResolveSummary(remote, local);
        Author = FirstNonEmpty(remote?.Author, local?.Manifest?.Author);
        License = FirstNonEmpty(remote?.License, local?.Manifest?.License);
        PrivacyNote = FirstNonEmpty(remote?.PrivacyNote?.Resolve(), local?.Manifest?.PrivacyNote);

        var localIcon = local is not null ? PluginAssets.ResolveIcon(local.Directory, local.Manifest?.Icon) : null;
        IconSource = localIcon ?? (RemoteUrlPolicy.IsAllowed(remote?.IconUrl) ? remote!.IconUrl : null);

        MarketStatus = state?.Status ?? PluginMarketStatus.Installed;
        LocalAvailability = local?.Availability;
        LocalVersion = local?.Manifest?.Version;
        RemoteVersion = remote?.Latest.Version;

        VersionText = BuildVersionText(MarketStatus, LocalVersion, RemoteVersion);
        PublishedDateText = remote is { Latest.PublishedAt: var dt } && dt != default
            ? dt.LocalDateTime.ToString("yyyy-MM-dd")
            : string.Empty;
        SizeText = remote is { Latest.SizeBytes: > 0 }
            ? PluginRegistryStatus.FormatBytes(remote.Latest.SizeBytes)
            : local is { DllSize: > 0 } ? PluginRegistryStatus.FormatBytes(local.DllSize) : string.Empty;
        MetaLine = string.Join(" · ", new[] { Author, VersionText, License, SizeText, PublishedDateText }.Where(s => !string.IsNullOrWhiteSpace(s)));

        Capabilities = BuildCapabilities(remote, local);
        CapabilitiesText = string.Join("、", Capabilities);

        RepoUrl = RemoteUrlPolicy.IsAllowed(remote?.Repo) ? remote!.Repo : null;
        var rawHomepage = remote is not null ? remote.EffectiveHomepage : local?.Manifest?.Homepage;
        HomepageUrl = RemoteUrlPolicy.IsAllowed(rawHomepage)
            && !string.Equals(rawHomepage, RepoUrl, StringComparison.OrdinalIgnoreCase)
            ? rawHomepage
            : null;
        ReleaseUrl = RemoteUrlPolicy.IsAllowed(remote?.Latest.ReleaseUrl) ? remote!.Latest.ReleaseUrl : null;

        ZipSha256 = remote?.Latest.ZipSha256 ?? string.Empty;
        DllSha256 = !string.IsNullOrWhiteSpace(remote?.Latest.DllSha256) ? remote!.Latest.DllSha256 : (local?.DllSha256 ?? string.Empty);
        ManifestSha256 = !string.IsNullOrWhiteSpace(remote?.Latest.ManifestSha256) ? remote!.Latest.ManifestSha256 : (local?.ManifestSha256 ?? string.Empty);

        (StatusText, StatusGlyph, StatusLevel) = ResolveBadge(MarketStatus, local);
        LocalStatusNote = ResolveLocalStatusNote(MarketStatus, local);

        IsGameRunning = local?.Manifest is { } manifest && owner.IsAnyProcessRunning(manifest.ExeNames);
        BlockReason = IsGameRunning ? "游戏正在运行，请先退出游戏" : null;
        HasPendingBackup = local is not null && owner.HasPendingRegistryBackup(Id);

        CanInstall = remote is not null && MarketStatus == PluginMarketStatus.NotInstalled;
        CanUpdate = remote is not null && MarketStatus == PluginMarketStatus.UpdateAvailable;
        CanReinstall = remote is not null && MarketStatus == PluginMarketStatus.Installed && !IsGameRunning;
        CanEnable = local is not null && local.Availability is PluginAvailability.Untrusted or PluginAvailability.HashChanged;
        EnableLabel = local?.Availability == PluginAvailability.HashChanged ? "重新确认并启用" : "查看并启用";
        ShowDisable = local is not null && local.Availability == PluginAvailability.Ready;
        CanDisable = ShowDisable && !IsGameRunning;
        CanDelete = local is not null && !IsGameRunning;

        PrimaryActionLabel = CanInstall ? "安装"
            : CanUpdate ? "更新"
            : CanEnable ? EnableLabel
            : string.Empty;
        UpdateButtonLabel = !string.IsNullOrWhiteSpace(RemoteVersion) ? $"更新到 v{RemoteVersion}" : "更新";

        PrimaryActionCommand = new AsyncRelayCommand(InvokePrimaryActionAsync, () => HasPrimaryAction && !IsBusy);
        InstallOrUpdateCommand = new AsyncRelayCommand(() => _owner.InstallOrUpdateAsync(this), () => (CanInstall || CanUpdate || CanReinstall) && !IsBusy);
        CancelInstallCommand = new RelayCommand(() => _owner.CancelInstall(this), () => IsBusy);
        EnableCommand = new AsyncRelayCommand(() => _owner.EnableAsync(this), () => CanEnable && !IsBusy);
        DisableCommand = new RelayCommand(() => _owner.Disable(this), () => CanDisable && !IsBusy);
        DeleteCommand = new AsyncRelayCommand(() => _owner.DeleteAsync(this), () => CanDelete && !IsBusy);
        OpenFolderCommand = new RelayCommand(() => _owner.OpenFolder(this), () => IsInstalled);
        RestoreBackupCommand = new RelayCommand(() => _owner.RestoreBackup(this), () => HasPendingBackup);
        OpenRepoCommand = new RelayCommand(() => _owner.OpenExternalUrl(RepoUrl), () => HasRepoUrl);
        OpenHomepageCommand = new RelayCommand(() => _owner.OpenExternalUrl(HomepageUrl), () => HasHomepageUrl);
        OpenReleaseCommand = new RelayCommand(() => _owner.OpenExternalUrl(ReleaseUrl), () => HasReleaseUrl);
    }

    public PluginRegistryEntry? Remote { get; }

    public PluginEntry? Local { get; }

    public string Id { get; }

    public string DisplayName { get; }

    public string Summary { get; }

    public bool HasSummary => Summary.Length > 0;

    public string Author { get; }

    public bool HasAuthor => Author.Length > 0;

    public string License { get; }

    public string PrivacyNote { get; }

    public bool HasPrivacyNote => PrivacyNote.Length > 0;

    public string? IconSource { get; }

    public bool HasIcon => !string.IsNullOrEmpty(IconSource);

    public PluginMarketStatus MarketStatus { get; }

    public PluginAvailability? LocalAvailability { get; }

    public string? LocalVersion { get; }

    public string? RemoteVersion { get; }

    public string VersionText { get; }

    public bool HasVersion => VersionText.Length > 0;

    public string PublishedDateText { get; }

    public string SizeText { get; }

    public string MetaLine { get; }

    public IReadOnlyList<string> Capabilities { get; }

    public string CapabilitiesText { get; }

    public bool HasCapabilities => Capabilities.Count > 0;

    public string? RepoUrl { get; }

    public string? HomepageUrl { get; }

    public string? ReleaseUrl { get; }

    public bool HasRepoUrl => RepoUrl is not null;

    public bool HasHomepageUrl => HomepageUrl is not null;

    public bool HasReleaseUrl => ReleaseUrl is not null;

    public bool HasAnyLinks => HasRepoUrl || HasHomepageUrl || HasReleaseUrl;

    public bool HasAuthorNotes => HasPrivacyNote || HasAnyLinks;

    public string ZipSha256 { get; }

    public string ZipSha256Formatted => PluginsViewModel.FormatHash(ZipSha256);

    public bool HasZipSha256 => ZipSha256.Length > 0;

    public string DllSha256 { get; }

    public string DllSha256Formatted => PluginsViewModel.FormatHash(DllSha256);

    public bool HasDllSha256 => DllSha256.Length > 0;

    public string ManifestSha256 { get; }

    public string ManifestSha256Formatted => PluginsViewModel.FormatHash(ManifestSha256);

    public bool HasManifestSha256 => ManifestSha256.Length > 0;

    public bool HasHashes => HasZipSha256 || HasDllSha256 || HasManifestSha256;

    public string StatusText { get; }

    public string StatusGlyph { get; }

    public string StatusLevel { get; }

    public bool IsStatusSuccess => StatusLevel == "success";

    public bool IsStatusAccent => StatusLevel == "accent";

    public bool IsStatusCaution => StatusLevel == "caution";

    public bool IsStatusCritical => StatusLevel == "critical";

    public bool IsStatusNeutral => StatusLevel == "neutral";

    public string LocalStatusNote { get; }

    public bool HasLocalStatusNote => LocalStatusNote.Length > 0;

    public bool IsInstalled => Local is not null;

    public bool IsGameRunning { get; }

    public string? BlockReason { get; }

    public bool HasBlockReason => BlockReason is not null;

    public bool HasPendingBackup { get; }

    public bool CanInstall { get; }

    public bool CanUpdate { get; }

    public bool CanReinstall { get; }

    public bool CanEnable { get; }

    public string EnableLabel { get; }

    public bool ShowDisable { get; }

    public bool CanDisable { get; }

    public bool CanDelete { get; }

    public string PrimaryActionLabel { get; }

    public string UpdateButtonLabel { get; }

    public bool HasPrimaryAction => PrimaryActionLabel.Length > 0;

    public bool CanInvokePrimaryAction => HasPrimaryAction && !IsBusy;

    public bool ShowInstallButton => CanInstall && !IsBusy;

    public bool ShowUpdateButton => CanUpdate && !IsBusy;

    public bool ShowEnableButton => CanEnable && !IsBusy;

    public bool ShowDisableButton => ShowDisable && !IsBusy;

    public bool IsSelected
    {
        get => _isSelected;
        internal set => SetProperty(ref _isSelected, value);
    }

    public bool IsNotBusy => !IsBusy;

    public bool IsBusy
    {
        get => _isBusy;
        internal set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsNotBusy));
                OnPropertyChanged(nameof(CanInvokePrimaryAction));
                OnPropertyChanged(nameof(ShowInstallButton));
                OnPropertyChanged(nameof(ShowUpdateButton));
                OnPropertyChanged(nameof(ShowEnableButton));
                OnPropertyChanged(nameof(ShowDisableButton));
                PrimaryActionCommand.NotifyCanExecuteChanged();
                InstallOrUpdateCommand.NotifyCanExecuteChanged();
                CancelInstallCommand.NotifyCanExecuteChanged();
                EnableCommand.NotifyCanExecuteChanged();
                DisableCommand.NotifyCanExecuteChanged();
                DeleteCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        internal set => SetProperty(ref _progressPercent, value);
    }

    public bool IsProgressIndeterminate
    {
        get => _isProgressIndeterminate;
        internal set => SetProperty(ref _isProgressIndeterminate, value);
    }

    public string ProgressText
    {
        get => _progressText;
        internal set => SetProperty(ref _progressText, value);
    }

    public string Notice
    {
        get => _notice;
        internal set
        {
            if (SetProperty(ref _notice, value))
            {
                OnPropertyChanged(nameof(HasNotice));
            }
        }
    }

    public bool HasNotice => _notice.Length > 0;

    public string Error
    {
        get => _error;
        internal set
        {
            if (SetProperty(ref _error, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => _error.Length > 0;

    public AsyncRelayCommand PrimaryActionCommand { get; }

    public AsyncRelayCommand InstallOrUpdateCommand { get; }

    public RelayCommand CancelInstallCommand { get; }

    public AsyncRelayCommand EnableCommand { get; }

    public RelayCommand DisableCommand { get; }

    public AsyncRelayCommand DeleteCommand { get; }

    public RelayCommand OpenFolderCommand { get; }

    public RelayCommand RestoreBackupCommand { get; }

    public RelayCommand OpenRepoCommand { get; }

    public RelayCommand OpenHomepageCommand { get; }

    public RelayCommand OpenReleaseCommand { get; }

    internal bool MatchesQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        return Contains(Id, query)
            || Contains(DisplayName, query)
            || Contains(Remote?.DisplayName.En, query)
            || Contains(Summary, query)
            || Contains(Remote?.Summary.En, query)
            || Contains(Author, query)
            || Contains(CapabilitiesText, query);
    }

    private Task InvokePrimaryActionAsync() =>
        CanInstall || CanUpdate
            ? _owner.InstallOrUpdateAsync(this)
            : CanEnable ? _owner.EnableAsync(this) : Task.CompletedTask;

    private static bool Contains(string? source, string query) =>
        !string.IsNullOrEmpty(source) && source.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static string FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))?.Trim() ?? string.Empty;

    private static string ResolveDisplayName(PluginRegistryEntry? remote, PluginEntry? local) =>
        FirstNonEmpty(remote?.DisplayName.Resolve(), local?.Manifest?.DisplayName, remote?.Id, local?.Id);

    private static string ResolveSummary(PluginRegistryEntry? remote, PluginEntry? local) =>
        FirstNonEmpty(remote?.Summary.Resolve(), local?.Manifest?.Description);

    private static string BuildVersionText(PluginMarketStatus status, string? localVersion, string? remoteVersion)
    {
        if (status == PluginMarketStatus.UpdateAvailable && !string.IsNullOrWhiteSpace(localVersion) && !string.IsNullOrWhiteSpace(remoteVersion))
        {
            return $"v{localVersion} → v{remoteVersion}";
        }

        if (!string.IsNullOrWhiteSpace(remoteVersion))
        {
            return "v" + remoteVersion;
        }

        return !string.IsNullOrWhiteSpace(localVersion) ? "v" + localVersion : string.Empty;
    }

    private static IReadOnlyList<string> BuildCapabilities(PluginRegistryEntry? remote, PluginEntry? local)
    {
        if (local?.Manifest is { } manifest)
        {
            return PluginsViewModel.CapabilityLabels(manifest).ToList();
        }

        var labels = new List<string>();
        foreach (var cap in remote?.Caps ?? [])
        {
            var label = cap switch
            {
                "injects" => "会注入游戏进程",
                "createsProcess" => "自行创建游戏进程",
                "needsArgs" => "需要启动参数",
                "hotParams" => "支持热调",
                "disableTouchUi" => "支持关闭触屏界面",
                _ => null,
            };
            if (label is not null && !labels.Contains(label))
            {
                labels.Add(label);
            }
        }

        return labels;
    }

    private static (string Text, string Glyph, string Level) ResolveBadge(PluginMarketStatus status, PluginEntry? local) => status switch
    {
        PluginMarketStatus.RequiresNewerSparxie => ("需要更新 Sparxie", "\uE711", "critical"),
        PluginMarketStatus.NotInstalled => ("未安装", "\uE896", "neutral"),
        PluginMarketStatus.UpdateAvailable => ("可更新", "\uE895", "accent"),
        _ => local?.Availability switch
        {
            PluginAvailability.Ready => ("已启用", "\uE73E", "success"),
            PluginAvailability.Untrusted => ("未启用", "\uE7BA", "neutral"),
            PluginAvailability.HashChanged => ("文件已变化", "\uE7BA", "caution"),
            PluginAvailability.AbiTooNew => ("需要更新 Sparxie", "\uE711", "critical"),
            _ => ("无效", "\uE711", "critical"),
        },
    };

    private static string ResolveLocalStatusNote(PluginMarketStatus status, PluginEntry? local)
    {
        if (local is null)
        {
            return string.Empty;
        }

        if (local.Availability == PluginAvailability.Invalid && !string.IsNullOrWhiteSpace(local.Reason))
        {
            return local.Reason!;
        }

        if (status == PluginMarketStatus.UpdateAvailable)
        {
            return $"本地状态：{PluginsViewModel.StatusText(local)}";
        }

        return string.Empty;
    }
}

/// <summary>社区插件市场 ViewModel：负责加载远端/缓存索引、搜索/标签过滤、下载校验安装，并严格复用 <see cref="PluginsViewModel"/> 的信任启用与管理边界。</summary>
public sealed class PluginMarketViewModel : ObservableObject
{
    private readonly PluginRegistryClient _registry;
    private readonly PluginCatalog _catalog;
    private readonly PluginsViewModel _plugins;
    private readonly string _dataRoot;
    private readonly Func<UpdateSourcePreference> _getSourcePreference;
    private readonly Func<IReadOnlyList<string>, bool> _isAnyProcessRunning;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher;
    private readonly Dictionary<string, (string? Notice, string? Error)> _itemFeedback = new(StringComparer.Ordinal);

    private IReadOnlyList<PluginRegistryEntry> _remoteEntries = [];
    private List<PluginMarketItemViewModel> _allItems = [];
    private PluginMarketItemViewModel? _selectedItem;
    private PluginMarketTab _selectedTab = PluginMarketTab.Discover;
    private string _searchQuery = string.Empty;
    private bool _isLoading;
    private bool _isFromCache;
    private string _warningMessage = string.Empty;
    private string _errorMessage = string.Empty;
    private bool _hasLoadedOnce;
    private bool _isNarrowLayout;
    private bool _isNarrowDetailOpen;
    private int _discoverCount;
    private int _installedCount;
    private CancellationTokenSource? _activeInstallCts;
    private string? _activeInstallId;
    private double _activeInstallPercent;
    private bool _activeInstallIndeterminate;
    private string _activeInstallText = string.Empty;

    public PluginMarketViewModel(
        PluginRegistryClient registry,
        PluginCatalog catalog,
        PluginsViewModel plugins,
        string dataRoot,
        Func<UpdateSourcePreference>? getSourcePreference = null,
        Func<IReadOnlyList<string>, bool>? isAnyProcessRunning = null)
    {
        _registry = registry;
        _catalog = catalog;
        _plugins = plugins;
        _dataRoot = dataRoot;
        _getSourcePreference = getSourcePreference ?? (() => UpdateSourcePreference.Auto);
        _isAnyProcessRunning = isAnyProcessRunning ?? GameProcessDetector.IsAnyRunning;
        _dispatcher = TryGetDispatcher();

        OpenUrl = DefaultOpenUrl;
        RefreshCommand = new AsyncRelayCommand(() => LoadAsync(forceRefresh: true), () => !IsLoading);
        CloseDetailCommand = new RelayCommand(() => IsNarrowDetailOpen = false);

        _plugins.Changed += OnLocalPluginsChanged;
        RebuildItems();
    }

    public ObservableCollection<PluginMarketItemViewModel> FilteredItems { get; } = [];

    /// <summary>转发到 <see cref="PluginsViewModel.Confirm"/>，便于无头测试统一注入确认框。</summary>
    public Func<PluginConfirmation, Task<bool>> Confirm
    {
        get => _plugins.Confirm;
        set => _plugins.Confirm = value;
    }

    /// <summary>打开外链的委托（默认只放行 <see cref="RemoteUrlPolicy.IsAllowed"/> 的 https 链接；无头测试可注入）。</summary>
    public Func<string, bool> OpenUrl { get; set; }

    public AsyncRelayCommand RefreshCommand { get; }

    public RelayCommand CloseDetailCommand { get; }

    public PluginMarketTab SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (SetProperty(ref _selectedTab, value))
            {
                IsNarrowDetailOpen = false;
                OnPropertyChanged(nameof(IsDiscoverTab));
                OnPropertyChanged(nameof(IsInstalledTab));
                ApplyFilter();
            }
        }
    }

    public bool IsDiscoverTab => SelectedTab == PluginMarketTab.Discover;

    public bool IsInstalledTab => SelectedTab == PluginMarketTab.Installed;

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value ?? string.Empty))
            {
                ApplyFilter();
            }
        }
    }

    public PluginMarketItemViewModel? SelectedItem
    {
        get => _selectedItem;
        private set
        {
            var previous = _selectedItem;
            if (!SetProperty(ref _selectedItem, value))
            {
                return;
            }

            if (previous is not null)
            {
                previous.IsSelected = false;
            }

            if (value is not null)
            {
                value.IsSelected = true;
            }

            OnPropertyChanged(nameof(HasSelectedItem));
            OnPropertyChanged(nameof(ShowDetailPane));
        }
    }

    public bool HasSelectedItem => SelectedItem is not null;

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                RefreshCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(ShowEmptyState));
            }
        }
    }

    public bool IsFromCache
    {
        get => _isFromCache;
        private set => SetProperty(ref _isFromCache, value);
    }

    public string WarningMessage
    {
        get => _warningMessage;
        private set
        {
            if (SetProperty(ref _warningMessage, value))
            {
                OnPropertyChanged(nameof(HasWarning));
            }
        }
    }

    public bool HasWarning => _warningMessage.Length > 0;

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(ShowEmptyState));
            }
        }
    }

    public bool HasError => _errorMessage.Length > 0;

    public int DiscoverCount
    {
        get => _discoverCount;
        private set
        {
            if (SetProperty(ref _discoverCount, value))
            {
                OnPropertyChanged(nameof(DiscoverTabLabel));
            }
        }
    }

    public int InstalledCount
    {
        get => _installedCount;
        private set
        {
            if (SetProperty(ref _installedCount, value))
            {
                OnPropertyChanged(nameof(InstalledTabLabel));
            }
        }
    }

    public string DiscoverTabLabel => DiscoverCount > 0 ? $"发现（{DiscoverCount}）" : "发现";

    public string InstalledTabLabel => InstalledCount > 0 ? $"已安装（{InstalledCount}）" : "已安装";

    public bool HasItems => FilteredItems.Count > 0;

    public bool ShowEmptyState => !IsLoading && !HasError && FilteredItems.Count == 0;

    public string EmptyStateText => !string.IsNullOrWhiteSpace(SearchQuery)
        ? "没有匹配的插件"
        : SelectedTab == PluginMarketTab.Installed ? "尚未安装插件" : "暂无可用插件";

    /// <summary>窄视口（&lt; 960 DIP）时启用单栏 + 可返回详情页；宽视口时采用左右主从布局。</summary>
    public bool IsNarrowLayout
    {
        get => _isNarrowLayout;
        set
        {
            if (!SetProperty(ref _isNarrowLayout, value))
            {
                return;
            }

            if (!value)
            {
                _isNarrowDetailOpen = false;
                if (SelectedItem is null && FilteredItems.Count > 0)
                {
                    SelectedItem = FilteredItems[0];
                }
            }

            NotifyLayoutVisibility();
        }
    }

    public bool IsNarrowDetailOpen
    {
        get => _isNarrowDetailOpen;
        private set
        {
            if (SetProperty(ref _isNarrowDetailOpen, value))
            {
                NotifyLayoutVisibility();
            }
        }
    }

    public bool ShowListPane => !IsNarrowLayout || !IsNarrowDetailOpen;

    public bool ShowDetailPane => SelectedItem is not null && (!IsNarrowLayout || IsNarrowDetailOpen);

    public bool ShowNarrowBackHeader => IsNarrowLayout && IsNarrowDetailOpen;

    /// <summary>首次进入市场页时同步展示缓存，并后台刷新远端索引。</summary>
    public void EnsureLoaded()
    {
        IsNarrowDetailOpen = false;
        if (!_hasLoadedOnce && _remoteEntries.Count == 0 && _registry.TryLoadCachedIndex() is { } cached)
        {
            _remoteEntries = cached.Plugins;
            IsFromCache = true;
            RebuildItems();
        }

        if (!_hasLoadedOnce && !IsLoading)
        {
            _ = LoadAsync(forceRefresh: false);
        }
        else
        {
            RebuildItems();
        }
    }

    public async Task LoadAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        if (IsLoading)
        {
            return;
        }

        IsLoading = true;
        ErrorMessage = string.Empty;
        WarningMessage = string.Empty;

        if (!forceRefresh && _remoteEntries.Count == 0 && _registry.TryLoadCachedIndex() is { } cached)
        {
            _remoteEntries = cached.Plugins;
            IsFromCache = true;
            RebuildItems();
        }

        try
        {
            var result = await _registry.FetchIndexAsync(_getSourcePreference(), cancellationToken).ConfigureAwait(true);
            _remoteEntries = result.Index.Plugins;
            IsFromCache = result.FromCache;
            WarningMessage = result.Warning ?? string.Empty;
            _hasLoadedOnce = true;
            RebuildItems();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 取消刷新不报错
        }
        catch (Exception ex)
        {
            DesktopLog.Write("拉取插件市场索引失败", ex);
            ErrorMessage = ex is AggregateException
                ? "无法连接插件市场索引，请检查网络后重试。"
                : $"加载插件市场失败：{ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    public void SelectItem(PluginMarketItemViewModel? item, bool openDetailOnNarrow = true)
    {
        SelectedItem = item;
        if (openDetailOnNarrow && IsNarrowLayout && item is not null)
        {
            IsNarrowDetailOpen = true;
        }
    }

    public async Task InstallOrUpdateAsync(PluginMarketItemViewModel item, CancellationToken cancellationToken = default)
    {
        if (item.Remote is not { } remote)
        {
            return;
        }

        var id = item.Id;
        var current = FindItem(id) ?? item;

        if (_activeInstallId is not null)
        {
            current.Error = "当前已有插件正在下载安装，请稍候。";
            return;
        }

        if (item.MarketStatus == PluginMarketStatus.RequiresNewerSparxie)
        {
            current.Error = $"该插件需要更新版本的 Sparxie（需要 ABI {remote.AbiMajor}）。";
            return;
        }

        // 发起安装/更新前实时重扫本地插件，避免条目构造后启动的游戏绕过拦截。
        if (IsPluginGameRunningNow(id))
        {
            const string runningMessage = "该插件对应的游戏正在运行，请先退出游戏再更新。";
            _itemFeedback[id] = (null, runningMessage);
            current.Error = runningMessage;
            return;
        }

        _itemFeedback.Remove(id);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _activeInstallCts = linkedCts;
        _activeInstallId = id;
        _activeInstallPercent = 0;
        _activeInstallIndeterminate = true;
        _activeInstallText = "正在连接下载源…";

        current.Error = string.Empty;
        current.Notice = string.Empty;
        ApplyActiveStateTo(current);

        var progress = new InlineProgress<UpdateProgress>(p => Dispatch(() => UpdateActiveProgress(id, p)));
        try
        {
            var stagingRoot = Path.Combine(_dataRoot, "plugin-staging");
            var result = await _registry.DownloadAndInstallAsync(
                remote,
                _catalog.PluginsRoot,
                stagingRoot,
                _getSourcePreference(),
                progress,
                linkedCts.Token).ConfigureAwait(true);

            if (!result.Success)
            {
                _itemFeedback[id] = (null, result.Message);
                ClearActiveInstall(id, linkedCts, item);
                if (FindItem(id) is { } failedItem)
                {
                    failedItem.Error = result.Message;
                }

                return;
            }

            // 严禁自动启用：落盘完成后先清掉活跃下载态再刷新列表，引导用户手动核对哈希并启用。
            var notice = result.AlreadyUpToDate
                ? "已安装相同版本，没有改动。"
                : result.Replaced
                    ? "已更新到插件目录，请点击「重新确认并启用」核对哈希。"
                    : "已下载到插件目录，请点击「查看并启用」核对哈希后启用。";
            _itemFeedback[id] = (notice, null);
            ClearActiveInstall(id, linkedCts, item);
            _plugins.Refresh();
        }
        catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
        {
            _itemFeedback.Remove(id);
            ClearActiveInstall(id, linkedCts, item);
            if (FindItem(id) is { } cancelledItem)
            {
                cancelledItem.Notice = string.Empty;
                cancelledItem.Error = string.Empty;
            }
        }
        finally
        {
            ClearActiveInstall(id, linkedCts, item);
        }
    }

    public void CancelInstall(PluginMarketItemViewModel item)
    {
        if (string.Equals(_activeInstallId, item.Id, StringComparison.Ordinal))
        {
            var cts = _activeInstallCts;
            try
            {
                cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 取消与结束并发时忽略已释放令牌
            }
        }
    }

    internal bool IsAnyProcessRunning(IReadOnlyList<string> exeNames) => _isAnyProcessRunning(exeNames);

    public async Task EnableAsync(PluginMarketItemViewModel item)
    {
        _itemFeedback.Remove(item.Id);
        await _plugins.EnableAsync(item.Id).ConfigureAwait(true);
    }

    public void Disable(PluginMarketItemViewModel item)
    {
        _itemFeedback.Remove(item.Id);
        _plugins.Disable(item.Id);
    }

    public async Task DeleteAsync(PluginMarketItemViewModel item)
    {
        _itemFeedback.Remove(item.Id);
        await _plugins.DeleteAsync(item.Id).ConfigureAwait(true);
    }

    public void OpenFolder(PluginMarketItemViewModel item)
    {
        if (item.Local is { } local)
        {
            _plugins.OpenFolder(local.Directory);
        }
    }

    public void RestoreBackup(PluginMarketItemViewModel item) => _plugins.RestoreBackupNow(item.Id);

    public bool HasPendingRegistryBackup(string id) => _plugins.HasPendingRegistryBackup(id);

    public void OpenExternalUrl(string? url)
    {
        if (!RemoteUrlPolicy.IsAllowed(url))
        {
            return;
        }

        OpenUrl(url!);
    }

    private void OnLocalPluginsChanged() => Dispatch(RebuildItems);

    private void RebuildItems()
    {
        var locals = _catalog.Scan();
        var localById = locals.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var pluginNotices = _plugins.Items
            .Where(item => item.HasNotice)
            .ToDictionary(item => item.Entry.Id, item => item.Notice, StringComparer.Ordinal);
        var built = new List<PluginMarketItemViewModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var remote in _remoteEntries)
        {
            localById.TryGetValue(remote.Id, out var local);
            var state = PluginRegistryStatus.Compare(remote, local);
            var (notice, error) = _itemFeedback.GetValueOrDefault(remote.Id);
            notice ??= pluginNotices.GetValueOrDefault(remote.Id);
            var vm = new PluginMarketItemViewModel(this, remote, local, state, notice, error);
            if (string.Equals(vm.Id, _activeInstallId, StringComparison.Ordinal))
            {
                ApplyActiveStateTo(vm);
            }

            built.Add(vm);
            seen.Add(remote.Id);
        }

        foreach (var local in locals)
        {
            if (seen.Add(local.Id))
            {
                var (notice, error) = _itemFeedback.GetValueOrDefault(local.Id);
                notice ??= pluginNotices.GetValueOrDefault(local.Id);
                var vm = new PluginMarketItemViewModel(this, null, local, null, notice, error);
                if (string.Equals(vm.Id, _activeInstallId, StringComparison.Ordinal))
                {
                    ApplyActiveStateTo(vm);
                }

                built.Add(vm);
            }
        }

        _allItems = built;
        DiscoverCount = _remoteEntries.Count;
        InstalledCount = locals.Count;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var previousId = SelectedItem?.Id;
        var query = SearchQuery.Trim();

        IEnumerable<PluginMarketItemViewModel> source = SelectedTab == PluginMarketTab.Discover
            ? _allItems.Where(item => item.Remote is not null)
            : _allItems.Where(item => item.IsInstalled);

        if (query.Length > 0)
        {
            source = source.Where(item => item.MatchesQuery(query));
        }

        FilteredItems.Clear();
        foreach (var item in source)
        {
            FilteredItems.Add(item);
        }

        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(EmptyStateText));

        var matched = previousId is not null
            ? FilteredItems.FirstOrDefault(item => string.Equals(item.Id, previousId, StringComparison.Ordinal))
            : null;
        if (matched is not null)
        {
            SelectedItem = matched;
        }
        else if (!IsNarrowLayout && FilteredItems.Count > 0)
        {
            SelectedItem = FilteredItems[0];
        }
        else
        {
            SelectedItem = null;
            IsNarrowDetailOpen = false;
        }
    }

    private PluginMarketItemViewModel? FindItem(string id) =>
        _allItems.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));

    private bool IsPluginGameRunningNow(string id) =>
        _catalog.Scan().FirstOrDefault(entry => string.Equals(entry.Id, id, StringComparison.Ordinal))?.Manifest is { } manifest
        && _isAnyProcessRunning(manifest.ExeNames);

    private void ApplyActiveStateTo(PluginMarketItemViewModel item)
    {
        item.IsProgressIndeterminate = _activeInstallIndeterminate;
        item.ProgressPercent = _activeInstallPercent;
        item.ProgressText = _activeInstallText;
        item.IsBusy = true;
    }

    private void UpdateActiveProgress(string id, UpdateProgress progress)
    {
        if (!string.Equals(_activeInstallId, id, StringComparison.Ordinal))
        {
            return;
        }

        if (progress.State == UpdateState.Downloading && progress.TotalBytes > 0)
        {
            _activeInstallIndeterminate = false;
            _activeInstallPercent = Math.Clamp(progress.DownloadedBytes * 100.0 / progress.TotalBytes, 0, 100);
            _activeInstallText = $"正在下载 {PluginRegistryStatus.FormatBytes(progress.DownloadedBytes)} / {PluginRegistryStatus.FormatBytes(progress.TotalBytes)}";
        }
        else if (progress.State == UpdateState.Verifying)
        {
            _activeInstallIndeterminate = true;
            _activeInstallText = progress.StatusText ?? "正在校验文件完整性…";
        }
        else if (progress.State == UpdateState.Applying)
        {
            _activeInstallIndeterminate = true;
            _activeInstallText = progress.StatusText ?? "正在安装到插件目录…";
        }
        else
        {
            _activeInstallIndeterminate = true;
            _activeInstallText = progress.StatusText ?? "正在处理…";
        }

        if (FindItem(id) is { } current)
        {
            ApplyActiveStateTo(current);
        }
    }

    private void ClearActiveInstall(string id, CancellationTokenSource ownerCts, PluginMarketItemViewModel originalItem)
    {
        if (ReferenceEquals(_activeInstallCts, ownerCts))
        {
            _activeInstallCts = null;
            _activeInstallId = null;
            _activeInstallPercent = 0;
            _activeInstallIndeterminate = false;
            _activeInstallText = string.Empty;
        }

        originalItem.IsBusy = false;
        originalItem.ProgressText = string.Empty;
        if (FindItem(id) is { } current && !ReferenceEquals(current, originalItem))
        {
            current.IsBusy = false;
            current.ProgressText = string.Empty;
        }
    }

    private void NotifyLayoutVisibility()
    {
        OnPropertyChanged(nameof(ShowListPane));
        OnPropertyChanged(nameof(ShowDetailPane));
        OnPropertyChanged(nameof(ShowNarrowBackHeader));
    }

    private void Dispatch(Action action)
    {
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => action());
        }
        else
        {
            action();
        }
    }

    private static bool DefaultOpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"打开外部链接失败：{url}", ex);
            return false;
        }
    }

    private static Microsoft.UI.Dispatching.DispatcherQueue? TryGetDispatcher()
    {
        try
        {
            return Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        }
        catch
        {
            return null;
        }
    }

    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
