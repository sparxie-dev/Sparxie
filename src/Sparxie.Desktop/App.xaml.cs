using Microsoft.UI.Xaml;
using Sparxie.Desktop.Services;
using Sparxie.Desktop.ViewModels;
using Sparxie.Infrastructure.Playtime;
using Sparxie.Infrastructure.Plugins;
using Sparxie.Infrastructure.Zzz;

namespace Sparxie.Desktop;

public partial class App : Application
{
    public static Window? MainWindow { get; private set; }

    private readonly object _activationGate = new();
    private Window? _window;
    private string? _pendingActivationUri;
    private static SingleInstance? _singleInstance;

    /// <summary>开始退出时调用，提前释放单实例互斥体。</summary>
    public static void ReleaseSingleInstance() => _singleInstance?.Dispose();

    public App()
    {
        InitializeComponent();
        UnhandledException += (sender, e) => DesktopLog.Write("未捕获异常", e.Exception);
        // XAML 之外（线程池、任务）的致命异常也留一条日志，方便定位"打不开"。
        AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
            DesktopLog.Write("进程级未处理异常", e.ExceptionObject as Exception ?? new InvalidOperationException(e.ExceptionObject?.ToString()));
        TaskScheduler.UnobservedTaskException += (sender, e) => DesktopLog.Write("未观察到的任务异常", e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var startup = StartupArguments.Parse(GetCommandLineArguments(args));
        if (!string.IsNullOrWhiteSpace(startup.DataDir)
            && !Sparxie.Infrastructure.Configuration.AppDataDirectory.TrySetOverride(startup.DataDir, out var dataDirError))
        {
            DesktopLog.Write($"忽略无效的 --data-dir 参数：{startup.DataDir}", dataDirError);
        }

        var startupUri = startup.StartupUri;
        var instanceName = startup.ResolveInstanceName();

        // 同一会话已有实例在运行：通知它显示窗口（必要时转发 sparxie:// 链接），本进程直接退出。
        _singleInstance = SingleInstance.TryAcquire(OnSecondInstanceActivated, startupUri, instanceName);
        if (_singleInstance is null)
        {
            Environment.Exit(0);
            return;
        }

        var data = new DesktopDataService();
        try
        {
            data.Load();
        }
        catch (Exception ex)
        {
            // Keep the shell usable enough to show the failure instead of crashing before a window exists.
            DesktopLog.Write("配置加载失败", ex);
        }

        // 便携目录移动后若已启用 URL 协议，静默刷新 HKCU 注册表里的可执行文件路径。
        var urlProtocol = new UrlProtocolRegistrar();
        try
        {
            if (urlProtocol.EnsureCurrentIfEnabled(data.Preferences.EnableUrlProtocol))
            {
                DesktopLog.Write($"已更新 sparxie:// 协议命令：{urlProtocol.GetRegisteredCommand()}");
            }
        }
        catch (Exception ex)
        {
            DesktopLog.Write("同步 sparxie:// 协议注册失败", ex);
        }

        GameDirectory.Reload(); // 先读出已确认的插件游戏，主页和 Profile 校验才认识它们
        var playtimeStore = new PlaytimeStore(AppPaths.PlaytimeFilePath());
        var starwardPlaytimeReader = new StarwardPlaytimeReader(log: static (message, ex) =>
        {
            if (ex is null) DesktopLog.Write(message);
            else DesktopLog.Write(message, ex);
        });
        var zzzLayoutLibrary = new ZzzMobileLayoutLibrary(AppPaths.ZzzLayoutsDirectory);
        var launcher = new LauncherService();
        var homeViewModel = new HomeViewModel(data, launcher, playtimeStore, zzzLayoutLibrary: zzzLayoutLibrary, starwardPlaytimeReader: starwardPlaytimeReader);
        var updateCoordinator = new UpdateCoordinator(data, () => homeViewModel.HasAnyActiveGame);
        var settingsPanel = new SettingsPanelState();
        var settingsViewModel = new SettingsViewModel(data, updateCoordinator, urlProtocol);
        var pluginMarket = new PluginMarketViewModel(
            new PluginRegistryClient(AppPaths.DataRoot, log: msg => DesktopLog.Write(msg)),
            new PluginCatalog(CombinedGameCatalog.PluginsDirectory, new PluginTrustStore(CombinedGameCatalog.TrustFilePath)),
            settingsViewModel.Plugins,
            AppPaths.DataRoot,
            () => updateCoordinator.CurrentSource);
        var viewModel = new MainWindowViewModel(
            homeViewModel,
            new ProfileManagerViewModel(data, playtimeStore: playtimeStore, zzzLayoutLibrary: zzzLayoutLibrary, starwardPlaytimeReader: starwardPlaytimeReader),
            settingsViewModel,
            settingsPanel,
            pluginMarket);
        if (LaunchErrorInfo.FromConfigChanges(data.LoadChanges) is { } configProblem)
        {
            viewModel.Home.ShowStartupProblem(configProblem);
        }

        if (!AppPaths.IsWritable)
        {
            // 绿色便携：不悄悄把数据写到 AppData。写不进程序目录时明确告诉用户，由用户决定怎么处理。
            viewModel.Home.ShowStartupProblem(new LaunchErrorInfo(
                "程序目录不可写，配置、日志和缓存都无法保存",
                "Sparxie 装在需要管理员权限的位置。请以管理员身份运行 Sparxie，或把整个文件夹移到可写的位置（例如其它盘的普通目录）。",
                AppPaths.DataRoot));
        }

        var window = new MainWindow(viewModel, launcher, updateCoordinator);
        string? initialUri;
        lock (_activationGate)
        {
            _window = window;
            MainWindow = window;
            initialUri = _pendingActivationUri ?? startupUri;
            _pendingActivationUri = null;
        }

        window.Activate();
        if (!string.IsNullOrEmpty(initialUri))
        {
            window.DispatchExternalUri(initialUri);
        }
    }

    private void OnSecondInstanceActivated(string? uri)
    {
        MainWindow? window;
        lock (_activationGate)
        {
            window = _window as MainWindow;
            if (window is null)
            {
                if (!string.IsNullOrEmpty(uri))
                {
                    _pendingActivationUri = uri;
                }

                return;
            }
        }

        window.DispatcherQueue.TryEnqueue(() =>
        {
            window.BringToFront();
            if (!string.IsNullOrEmpty(uri))
            {
                window.DispatchExternalUri(uri);
            }
        });
    }

    private static IEnumerable<string> GetCommandLineArguments(LaunchActivatedEventArgs args)
    {
        foreach (var arg in Environment.GetCommandLineArgs().Skip(1))
        {
            yield return arg;
        }

        if (!string.IsNullOrWhiteSpace(args.Arguments))
        {
            yield return args.Arguments.Trim().Trim('"');
        }
    }
}
