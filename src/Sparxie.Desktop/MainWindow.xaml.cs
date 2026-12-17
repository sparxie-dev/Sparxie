using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Sparxie.Contracts.Models;
using Sparxie.Desktop.Services;
using Sparxie.Desktop.ViewModels;
using Sparxie.Desktop.Views;
using Sparxie.Infrastructure.Update;
using WinRT.Interop;

namespace Sparxie.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly LauncherService _launcher;
    private readonly MainWindowViewModel _viewModel;
    private readonly UpdateCoordinator? _updateCoordinator;
    private UpdateWindow? _updateWindow;
    private bool _rootLoaded;
    private string? _pendingExternalUri;
    private Control? _focusBeforeSettings;
    private Control? _focusBeforeProfiles;
    private Control? _focusBeforePluginMarket;

    public MainWindow(MainWindowViewModel viewModel, LauncherService launcher, UpdateCoordinator? updateCoordinator = null)
    {
        InitializeComponent();
        _launcher = launcher;
        _viewModel = viewModel;
        _updateCoordinator = updateCoordinator;
        if (Content is FrameworkElement root)
        {
            root.DataContext = viewModel;
            root.Loaded += OnRootLoaded;
        }
        Title = "Sparxie";
        Closed += OnClosed;
        TryConfigureWindow();
        TrySetWindowIcon();
        InitializeOcclusionMonitor();
        AppWindow.Closing += OnAppWindowClosing;
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidVisibilityChange || args.DidPresenterChange || args.DidSizeChange)
            {
                DispatcherQueue.TryEnqueue(UpdateWindowHidden);
            }
        };
        VisibilityChanged += (_, _) => UpdateWindowHidden();
        _viewModel.Settings.Saved += ApplyCloseBehavior;
        _viewModel.Settings.Saved += ApplyTheme;
        _viewModel.Settings.UpdateFound += OpenUpdateWindow;
        _viewModel.Settings.Plugins.Confirm = confirmation =>
            PluginConfirmDialog.ShowAsync((Content as FrameworkElement)?.XamlRoot, confirmation);
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainWindowViewModel.IsProfilesVisible)
                or nameof(MainWindowViewModel.IsPluginMarketVisible)
                or nameof(MainWindowViewModel.IsSettingsOpen))
            {
                ApplyTitleBarColors();
            }

            if (e.PropertyName == nameof(MainWindowViewModel.IsSettingsOpen))
            {
                if (_viewModel.IsSettingsOpen)
                {
                    SettingsDrawerView.UpdateWidth(Root.ActualWidth);
                }

                HandleLayerFocusChange(_viewModel.IsSettingsOpen, ref _focusBeforeSettings, SettingsDrawerView.FocusInitialControl, () => SettingsToggleButton);
            }
            else if (e.PropertyName == nameof(MainWindowViewModel.IsProfilesVisible))
            {
                HandleLayerFocusChange(_viewModel.IsProfilesVisible, ref _focusBeforeProfiles, ProfileManagerView.FocusInitialControl, () => HomePageView.PrimaryFocusTarget);
            }
            else if (e.PropertyName == nameof(MainWindowViewModel.IsPluginMarketVisible))
            {
                HandleLayerFocusChange(_viewModel.IsPluginMarketVisible, ref _focusBeforePluginMarket, PluginMarketView.FocusInitialControl, () => HomePageView.PrimaryFocusTarget);
            }
        };
        Root.SizeChanged += (_, e) => SettingsDrawerView.UpdateWidth(e.NewSize.Width);
        if (Content is FrameworkElement themeRoot)
        {
            themeRoot.ActualThemeChanged += (_, _) => UpdateThemeDependents();
        }

        ApplyTheme();
        ApplyCloseBehavior();
        Activated += OnFirstActivated;

        _viewModel.Home.PropertyChanged += OnHomePropertyChanged;
        _viewModel.Home.ConfirmFirstPluginLaunch = ConfirmFirstPluginLaunchAsync;
        _viewModel.Home.ConfirmExternalLaunch = ConfirmExternalLaunchAsync;
        _viewModel.Home.GameRunning += OnGameRunning;
        // 缓存背景在 HomeViewModel 构造期就同步设置了，早于这里订阅；补一次，否则启动时背景与主题色不会生效。
        if (_viewModel.Home.BackgroundPath is { } initial)
        {
            UpdateWindowBackground(initial);
            UpdateWindowTheme();
        }

        if (_viewModel.Home.BackgroundVideoPath is not null)
        {
            UpdateWindowVideo();
        }
        _ = LoadGameIconsAsync();
        _ = RunStartupUpdateCheckAsync();
    }

    private async Task RunStartupUpdateCheckAsync()
    {
        if (_updateCoordinator is null || !_updateCoordinator.AutoCheckUpdate)
        {
            return;
        }

        try
        {
            // 启动后延迟 4 秒后台静默检查，不阻塞首屏渲染。
            await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            var result = await _updateCoordinator.CheckForUpdateAsync(isManual: false).ConfigureAwait(false);
            if (result is { IsUpdateAvailable: true })
            {
                DispatcherQueue.TryEnqueue(() => OpenUpdateWindow(result));
            }
        }
        catch (Exception ex)
        {
            // 静默检查失败只记录日志，不弹窗打扰用户。
            DesktopLog.Write("启动静默检查更新失败", ex);
        }
    }

    private void OpenUpdateWindow(UpdateCheckResult result)
    {
        if (_updateCoordinator is null)
        {
            return;
        }

        if (_updateWindow is not null)
        {
            _updateWindow.Activate();
            return;
        }

        var vm = new UpdateViewModel(_updateCoordinator, result, result.MergedChangelogMarkdown);
        var window = new UpdateWindow(vm, ChosenTheme());
        window.Closed += (_, _) => _updateWindow = null;
        _updateWindow = window;
        window.Activate();
    }

    /// <summary>外部 sparxie://launch/ 链接启动前的安全确认：防止外部链接静默拉起游戏，默认按钮是“取消”。</summary>
    private async Task<bool> ConfirmExternalLaunchAsync(HomeViewModel.ExternalLaunchPrompt prompt)
    {
        if (_dialogOpen || Content is not FrameworkElement { XamlRoot: { } root })
        {
            return false;
        }

        _dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                RequestedTheme = DialogTheme.For(root),
                Title = "确认通过外部链接启动游戏",
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = $"外部链接请求启动「{prompt.GameName}」（配置：{prompt.ProfileName}，ID：{prompt.ProfileId}）。\n\n确认这是你主动触发的操作吗？",
                },
                PrimaryButtonText = "启动游戏",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        _rootLoaded = true;
        if (_pendingExternalUri is { } pending)
        {
            _pendingExternalUri = null;
            _ = HandleExternalUriAsync(pending);
        }
    }

    /// <summary>处理冷启动或单实例转发来的 sparxie:// 链接；界面尚未加载完时暂存到 Loaded 后执行。</summary>
    public void DispatchExternalUri(string rawUri)
    {
        if (!_rootLoaded)
        {
            _pendingExternalUri = rawUri;
            return;
        }

        _ = HandleExternalUriAsync(rawUri);
    }

    private async Task HandleExternalUriAsync(string rawUri)
    {
        try
        {
            await _viewModel.HandleExternalUriAsync(rawUri);
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"处理外部协议失败：{rawUri}", ex);
        }
    }

    /// <summary>首次启动注入类插件游戏前的提示：默认按钮是“取消”。</summary>
    private async Task<bool> ConfirmFirstPluginLaunchAsync(HomeViewModel.PluginLaunchPrompt prompt)
    {
        if (Content is not FrameworkElement { XamlRoot: { } root })
        {
            return true;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = DialogTheme.For(root),
            Title = $"首次启动「{prompt.GameName}」",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = "这个插件会向游戏进程注入代码，可能违反游戏用户协议，有被封号的风险。启动后插件会以管理员权限运行。",
            },
            PrimaryButtonText = "继续启动",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task LoadGameIconsAsync()
    {
        var service = new Services.GameBackgroundService();
        foreach (var game in Services.GameDirectory.Games)
        {
            try
            {
                var path = await service.GetGameIconPathAsync(game).ConfigureAwait(true)
                    ?? (game.IsThirdParty ? await service.GetExecutableIconPathAsync(_viewModel.Home.FirstExecutablePath(game)).ConfigureAwait(true) : null);
                if (path is not null)
                {
                    Services.GameIconCache.Set(game, path);
                }
            }
            catch
            {
                // 图标获取失败时标签退化为纯文字。
            }
        }

        _viewModel.Home.NotifyGameIconsLoaded();
    }

    private void OnHomePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HomeViewModel.SelectedGame))
        {
            _ = LoadGameIconsAsync(); // 填好 EXE 路径后，没有自带图标的插件游戏用 EXE 图标
        }

        if (e.PropertyName == nameof(HomeViewModel.BackgroundPath))
        {
            UpdateWindowBackground(_viewModel.Home.BackgroundPath);
        }
        else if (e.PropertyName == nameof(HomeViewModel.BackgroundThemePath))
        {
            UpdateWindowTheme();
        }
        else if (e.PropertyName == nameof(HomeViewModel.BackgroundVideoPath))
        {
            UpdateWindowVideo();
            UpdateOcclusionPollTimer();
        }
        else if (e.PropertyName == nameof(HomeViewModel.IsBackgroundPaused))
        {
            ApplyVideoPause();
            UpdateOcclusionPollTimer();
        }
    }

    private bool ShouldPlayVideo() =>
        !string.IsNullOrEmpty(_viewModel.Home.BackgroundVideoPath)
        && !_windowHidden
        && !_windowOccluded
        && !_viewModel.Home.IsBackgroundPaused;

    /// <summary>
    /// 动态背景：静音循环，盖在静态图上。
    /// 不可见 / 被全屏或无边框窗口遮挡 / 暂停 / 无视频时淡入静态遮罩并在过渡后彻底释放解码器与显存；恢复时按需重建。
    /// </summary>
    private async void UpdateWindowVideo()
    {
        _videoOpened = false;
        var version = ++_videoVersion;
        ++_releaseVersion;
        var path = _viewModel.Home.BackgroundVideoPath;
        if (!ShouldPlayVideo() || string.IsNullOrEmpty(path))
        {
            ScheduleReleaseVideo();
            return;
        }

        var hadPlayer = _hookedPlayer is not null;
        // 换成另一个视频（例如两个都是动态背景的游戏之间切换）：先让静态图遮罩淡入完全盖住旧视频，
        // 再换视频源，新视频打开后遮罩淡出——这样旧视频 → 新海报 → 新视频是连续的淡入淡出，不硬切。
        WindowPoster.Opacity = 1;
        WindowVideo.Visibility = Visibility.Visible;
        if (hadPlayer)
        {
            await Task.Delay(480);
            if (version != _videoVersion || !ShouldPlayVideo())
            {
                return;
            }
        }

        try
        {
            // 播放器和事件先建好再设视频源，避免“视频打开事件比订阅还早”导致一直不播。
            var player = EnsureVideoPlayer();
            SetVideoSource(player, path);
        }
        catch
        {
            ReleaseVideoPlayer();
        }
    }

    private Windows.Media.Playback.MediaPlayer EnsureVideoPlayer()
    {
        if (_hookedPlayer is { } existing)
        {
            return existing;
        }

        // 禁用原生 IsLoopingEnabled，避免 Media Foundation EOS 路径在循环播放时持续泄漏显存。
        var player = new Windows.Media.Playback.MediaPlayer
        {
            IsMuted = true,
            IsLoopingEnabled = false,
            AutoPlay = false,
        };
        player.MediaOpened += OnVideoMediaOpened;
        player.MediaFailed += OnVideoMediaFailed;
        player.MediaEnded += OnVideoMediaEnded;
        player.PlaybackSession.PositionChanged += OnVideoPositionChanged;
        WindowVideo.SetMediaPlayer(player);
        _hookedPlayer = player;
        return player;
    }

    private void OnVideoMediaOpened(Windows.Media.Playback.MediaPlayer sender, object args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_hookedPlayer, sender))
            {
                return;
            }

            _videoOpened = true;
            ApplyVideoPause();
        });
    }

    private void OnVideoMediaFailed(Windows.Media.Playback.MediaPlayer sender, Windows.Media.Playback.MediaPlayerFailedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_hookedPlayer, sender))
            {
                return;
            }

            ReleaseVideoPlayer();
            if (_viewModel.Home.IsUsingCustomBackground)
            {
                _viewModel.Home.FallbackFromBrokenCustomBackground();
            }
        });
    }

    private void OnVideoPositionChanged(Windows.Media.Playback.MediaPlaybackSession sender, object args)
    {
        try
        {
            var duration = sender.NaturalDuration;
            if (duration <= TimeSpan.FromSeconds(1))
            {
                return;
            }

            var position = sender.Position;
            if (position < duration - TimeSpan.FromMilliseconds(350))
            {
                if (position < duration - TimeSpan.FromSeconds(1))
                {
                    Interlocked.Exchange(ref _loopSeeking, 0);
                }

                return;
            }

            if (Interlocked.CompareExchange(ref _loopSeeking, 1, 0) != 0)
            {
                return;
            }

            sender.Position = TimeSpan.Zero;
        }
        catch
        {
            Interlocked.Exchange(ref _loopSeeking, 0);
        }
    }

    private void OnVideoMediaEnded(Windows.Media.Playback.MediaPlayer sender, object args)
    {
        var version = _videoVersion;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_hookedPlayer, sender) || version != _videoVersion || !ShouldPlayVideo())
            {
                return;
            }

            var path = _viewModel.Home.BackgroundVideoPath;
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            try
            {
                _videoOpened = false;
                SetVideoSource(sender, path);
            }
            catch
            {
                ReleaseVideoPlayer();
            }
        });
    }

    private void SetVideoSource(Windows.Media.Playback.MediaPlayer player, string path)
    {
        DisposeMediaSource(player);
        Interlocked.Exchange(ref _loopSeeking, 0);
        player.Source = Windows.Media.Core.MediaSource.CreateFromUri(new Uri(path));
    }

    private static void DisposeMediaSource(Windows.Media.Playback.MediaPlayer player)
    {
        var oldSource = player.Source as IDisposable;
        player.Source = null;
        oldSource?.Dispose();
    }

    private void ReleaseVideoPlayer(bool resetPosterOpacity = false)
    {
        ++_videoVersion;
        ++_releaseVersion;
        _videoOpened = false;
        Interlocked.Exchange(ref _loopSeeking, 0);
        if (_hookedPlayer is { } player)
        {
            _hookedPlayer = null;
            try
            {
                player.MediaOpened -= OnVideoMediaOpened;
                player.MediaFailed -= OnVideoMediaFailed;
                player.MediaEnded -= OnVideoMediaEnded;
                player.PlaybackSession.PositionChanged -= OnVideoPositionChanged;
            }
            catch
            {
                // 播放器已失效时忽略解绑异常。
            }

            try
            {
                player.Pause();
            }
            catch
            {
            }

            try
            {
                DisposeMediaSource(player);
            }
            catch
            {
            }

            try
            {
                WindowVideo.SetMediaPlayer(null);
            }
            catch
            {
            }

            try
            {
                player.Dispose();
            }
            catch
            {
            }
        }

        WindowVideo.Visibility = Visibility.Collapsed;
        WindowPoster.Opacity = resetPosterOpacity ? 0 : 1;
    }

    private async void ScheduleReleaseVideo()
    {
        var releaseVersion = ++_releaseVersion;
        WindowPoster.Opacity = 1;
        await Task.Delay(500);
        if (releaseVersion != _releaseVersion || ShouldPlayVideo())
        {
            return;
        }

        ReleaseVideoPlayer(resetPosterOpacity: string.IsNullOrEmpty(_viewModel.Home.BackgroundVideoPath));
    }

    private int _videoVersion;
    private int _releaseVersion;
    private int _loopSeeking;

    /// <summary>按窗口可见性与暂停状态决定视频层显示、播放或延迟释放。</summary>
    private void ApplyVideoPause()
    {
        if (!ShouldPlayVideo())
        {
            if (_hookedPlayer is not null)
            {
                ScheduleReleaseVideo();
            }
            else if (string.IsNullOrEmpty(_viewModel.Home.BackgroundVideoPath))
            {
                WindowPoster.Opacity = 0;
            }

            return;
        }

        if (_hookedPlayer is not { } player)
        {
            UpdateWindowVideo();
            return;
        }

        // 仅取消挂起的延迟释放，不递增 _videoVersion，避免误伤正在 480ms 过渡中的 UpdateWindowVideo。
        ++_releaseVersion;
        if (!_videoOpened)
        {
            return;
        }

        try
        {
            WindowVideo.Visibility = Visibility.Visible;
            WindowPoster.Opacity = 0;
            player.Play();
        }
        catch
        {
            // 播放器状态异常时忽略，静态图仍在。
        }
    }

    /// <summary>标题叠加图：换背景时先淡出旧的再淡入新的；没有叠加图就淡出后清掉。</summary>
    private async void UpdateWindowTheme()
    {
        var path = _viewModel.Home.BackgroundThemePath;
        WindowTheme.Opacity = 0;
        if (string.IsNullOrEmpty(path))
        {
            await Task.Delay(500);
            if (string.IsNullOrEmpty(_viewModel.Home.BackgroundThemePath))
            {
                WindowTheme.Source = null;
            }

            return;
        }

        try
        {
            await Task.Delay(120); // 让旧叠加图先开始淡出
            if (_viewModel.Home.BackgroundThemePath != path)
            {
                return;
            }

            WindowTheme.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path));
            WindowTheme.Opacity = 1;
        }
        catch
        {
            WindowTheme.Source = null;
        }
    }

    private bool _videoOpened;
    private bool _windowHidden;
    private bool _windowOccluded;
    private bool _windowActive = true;
    private FullscreenOcclusionMonitor? _occlusionMonitor;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _occlusionPollTimer;

    private void InitializeOcclusionMonitor()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        _occlusionMonitor = new FullscreenOcclusionMonitor(hwnd, OnWindowOcclusionChanged);
        _occlusionPollTimer = DispatcherQueue.CreateTimer();
        _occlusionPollTimer.Interval = TimeSpan.FromSeconds(2);
        _occlusionPollTimer.Tick += (_, _) => _occlusionMonitor?.Refresh();
        _windowOccluded = _occlusionMonitor.Refresh();
        UpdateOcclusionPollTimer();
    }

    private void OnWindowOcclusionChanged(bool occluded)
    {
        if (_windowOccluded == occluded)
        {
            return;
        }

        _windowOccluded = occluded;
        ApplyVideoPause();
        UpdateOcclusionPollTimer();
    }

    /// <summary>
    /// 仅在启动器失活、可见且存在未暂停的动态背景时启用低频兜底检测，
    /// 用于捕获前台游戏先以窗口模式激活、随后再切入全屏/无边框全屏的场景。
    /// </summary>
    private void UpdateOcclusionPollTimer()
    {
        if (_occlusionPollTimer is null)
        {
            return;
        }

        var shouldPoll = !_windowActive
            && !_windowHidden
            && !string.IsNullOrEmpty(_viewModel.Home.BackgroundVideoPath)
            && !_viewModel.Home.IsBackgroundPaused;
        if (shouldPoll)
        {
            if (!_occlusionPollTimer.IsRunning)
            {
                _occlusionPollTimer.Start();
            }
        }
        else if (_occlusionPollTimer.IsRunning)
        {
            _occlusionPollTimer.Stop();
        }
    }

    /// <summary>主窗口完全不可见：被隐藏（托盘）或最小化。</summary>
    private void UpdateWindowHidden()
    {
        var hidden = !AppWindow.IsVisible
            || (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized });
        if (hidden != _windowHidden)
        {
            _windowHidden = hidden;
            ApplyVideoPause();
            UpdateOcclusionPollTimer();
        }
    }

    private Storyboard? _fade;
    private Windows.Media.Playback.MediaPlayer? _hookedPlayer;

    private void UpdateWindowBackground(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            WindowPoster.Source = null;
            WindowBackground.Source = null;
            WindowBackground.Visibility = Visibility.Collapsed;
            WindowBackgroundFade.Source = null;
            WindowBackgroundFade.Opacity = 0;
            ApplyAccentAnalysis(AccentColorExtractor.DefaultAnalysis);
            return;
        }

        try
        {
            var next = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path));
            WindowPoster.Source = next;
            _ = ApplyAccentAsync(path);
            if (WindowBackground.Source is null)
            {
                WindowBackground.Source = next;
                WindowBackground.Visibility = Visibility.Visible;
                return;
            }

            // 新图叠在旧图之上淡入，结束后换到底层，避免切换游戏时硬切。
            _fade?.Stop();
            WindowBackgroundFade.Source = next;
            WindowBackgroundFade.Opacity = 0;
            var animation = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(450)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(animation, WindowBackgroundFade);
            Storyboard.SetTargetProperty(animation, "Opacity");
            var storyboard = new Storyboard();
            storyboard.Children.Add(animation);
            storyboard.Completed += (_, _) =>
            {
                WindowBackground.Source = next;
                WindowBackgroundFade.Opacity = 0;
                WindowBackgroundFade.Source = null;
            };
            _fade = storyboard;
            storyboard.Begin();
        }
        catch
        {
            WindowPoster.Source = null;
            WindowBackground.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>按背景图主色更新启动按钮：画刷是应用级资源，改 Color 即时生效。</summary>
    private async Task ApplyAccentAsync(string path)
    {
        try
        {
            await ApplyAccentCoreAsync(path);
        }
        catch (Exception ex)
        {
            DesktopLog.Write("应用主题色失败", ex);
        }
    }

    private void OnBackgroundImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (_viewModel.Home.IsUsingCustomBackground)
        {
            _viewModel.Home.FallbackFromBrokenCustomBackground();
        }
    }

    private async Task ApplyAccentCoreAsync(string path)
    {
        var analysis = await AccentColorExtractor.ExtractAnalysisAsync(path).ConfigureAwait(true);
        if (!string.Equals(_viewModel.Home.BackgroundPath, path, StringComparison.Ordinal))
        {
            return;
        }

        DesktopLog.Write($"主题色 {analysis.Accent} 亮度={analysis.AverageLuminance:F2} ({path})");
        ApplyAccentAnalysis(analysis);
    }

    private void ApplyAccentAnalysis(AccentColorExtractor.Analysis analysis)
    {
        BrightBackgroundScrim.Opacity = analysis.ScrimOpacity;

        var (accentColor, accentForeground) = AccentColorExtractor.EnsureReadablePair(analysis.Accent);
        var (hoverColor, hoverForeground) = AccentColorExtractor.EnsureReadablePair(Mix(accentColor, Colors.White, 0.88));
        SetBrushColor("LaunchAccentBrush", accentColor);
        SetBrushColor("LaunchAccentForegroundBrush", accentForeground);
        SetBrushColor("LaunchAccentHoverBrush", hoverColor);
        SetBrushColor("LaunchAccentHoverForegroundBrush", hoverForeground);
        SetBrushColor("LaunchAccentPressedBrush", Mix(accentColor, Colors.Black, 0.85));

        var palette = AccentColorExtractor.ComputeStartButtonPalette(accentColor, analysis.IsBrightBackground);
        SetBrushColor("StartButtonBrush", palette.Background);
        SetBrushColor("StartButtonHoverBrush", palette.Hover);
        SetBrushColor("StartButtonPressedBrush", palette.Pressed);
        SetBrushColor("StartButtonForegroundBrush", palette.Foreground);
        SetBrushColor("StartButtonHoverForegroundBrush", palette.HoverForeground);
        SetBrushColor("StartButtonPressedForegroundBrush", palette.PressedForeground);

        ApplySystemAccent(accentColor);
    }

    private static void SetBrushColor(string key, Windows.UI.Color color)
    {
        if (Application.Current.Resources[key] is SolidColorBrush brush)
        {
            brush.Color = color;
        }
    }

    /// <summary>
    /// 覆盖 SystemAccentColor 及其亮/暗变体（按 20% 递进与白/黑混合），
    /// 系统强调色按钮的悬停、按下色由它们派生；随后翻转一次 RequestedTheme 让 ThemeResource 重新取值。
    /// </summary>
    private AppWindowTitleBar? _titleBar;

    private ElementTheme ChosenTheme() => _viewModel.Settings.ThemeIndex switch
    {
        1 => ElementTheme.Light,
        2 => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    /// <summary>应用设置里选的主题（Default = 跟随系统），再刷新不随 ThemeResource 自动变化的部分。</summary>
    private void ApplyTheme()
    {
        var chosen = ChosenTheme();
        if (Content is FrameworkElement root && root.RequestedTheme != chosen)
        {
            root.RequestedTheme = chosen;
        }

        _updateWindow?.ApplyTheme(chosen);
        UpdateThemeDependents();
    }

    private bool IsLightTheme => Content is FrameworkElement { ActualTheme: ElementTheme.Light };

    private void UpdateThemeDependents()
    {
        if (SwitcherBrushes.IsLight != IsLightTheme)
        {
            SwitcherBrushes.IsLight = IsLightTheme;
            _viewModel.Home.NotifyGameIconsLoaded(); // 重建切换菜单里用代码建画刷的行
        }

        ApplyTitleBarColors();
    }

    /// <summary>
    /// 标题栏下面是什么决定它的颜色：主页上压着游戏背景图和深色渐变，固定用白字；二级全窗页（配置页、插件市场）跟随主题。
    /// 右上角的系统按钮在设置抽屉打开时压在抽屉面板上，浅色主题下同样要换成深色图标。
    /// </summary>
    private void ApplyTitleBarColors()
    {
        var onSubPage = _viewModel.IsProfilesVisible || _viewModel.IsPluginMarketVisible;
        AppTitleBar.RequestedTheme = onSubPage ? ElementTheme.Default : ElementTheme.Dark;

        if (_titleBar is null)
        {
            return;
        }

        var light = IsLightTheme && (onSubPage || _viewModel.IsSettingsOpen);
        var ink = light ? Windows.UI.Color.FromArgb(0xFF, 0x14, 0x16, 0x1A) : Colors.White;
        byte tone = light ? (byte)0x00 : (byte)0xFF;
        _titleBar.ButtonForegroundColor = ink;
        _titleBar.ButtonHoverForegroundColor = ink;
        _titleBar.ButtonPressedForegroundColor = ink;
        _titleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(0xB3, ink.R, ink.G, ink.B);
        _titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(light ? (byte)0x1F : (byte)0x40, tone, tone, tone);
        _titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(light ? (byte)0x33 : (byte)0x66, tone, tone, tone);
    }

    private void ApplySystemAccent(Windows.UI.Color color)
    {
        var res = Application.Current.Resources;
        res["SystemAccentColor"] = color;
        for (var i = 1; i <= 3; i++)
        {
            var percent = 1 - 0.2 * i;
            res[$"SystemAccentColorLight{i}"] = Mix(color, Colors.White, percent);
            res[$"SystemAccentColorDark{i}"] = Mix(color, Colors.Black, percent);
        }

        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = root.ActualTheme == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
            root.RequestedTheme = ChosenTheme();
        }
    }

    private static Windows.UI.Color Mix(Windows.UI.Color input, Windows.UI.Color blend, double percent) =>
        Windows.UI.Color.FromArgb(
            255,
            (byte)(input.R * percent + blend.R * (1 - percent)),
            (byte)(input.G * percent + blend.G * (1 - percent)),
            (byte)(input.B * percent + blend.B * (1 - percent)));

    /// <summary>
    /// Esc：设置打开时关设置，在设置页时返回主页。用按键事件而不是 KeyboardAccelerator——
    /// 后者会让框架给相关控件的 ToolTip 追加“Esc”快捷键提示。
    /// </summary>
    private void OnRootPreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape)
        {
            return;
        }

        // 有打开的弹窗、下拉框或 Flyout 时，让 Esc 先关闭最上层浮层，不误关抽屉或设置页。
        if (Root.XamlRoot is { } xamlRoot && VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot).Count > 0)
        {
            return;
        }

        if (_viewModel.IsSettingsOpen)
        {
            _viewModel.CloseSettingsCommand.Execute(null);
            e.Handled = true;
        }
        else if (_viewModel.IsProfilesVisible)
        {
            _viewModel.ShowHomeCommand.Execute(null);
            e.Handled = true;
        }
        else if (_viewModel.IsPluginMarketVisible)
        {
            if (_viewModel.PluginMarket.IsNarrowDetailOpen)
            {
                _viewModel.PluginMarket.CloseDetailCommand.Execute(null);
            }
            else
            {
                _viewModel.ShowHomeCommand.Execute(null);
            }

            e.Handled = true;
        }
    }

    private void HandleLayerFocusChange(bool opened, ref Control? savedFocus, Action focusInside, Func<Control?> fallback)
    {
        if (opened)
        {
            savedFocus = Root.XamlRoot is { } xamlRoot ? FocusManager.GetFocusedElement(xamlRoot) as Control : null;
            DispatcherQueue.TryEnqueue(() => focusInside());
            return;
        }

        var restore = savedFocus;
        savedFocus = null;
        DispatcherQueue.TryEnqueue(() => RestoreFocus(restore, fallback()));
    }

    private void RestoreFocus(Control? preferred, Control? fallback)
    {
        if (CanFocus(preferred) && preferred!.Focus(FocusState.Programmatic))
        {
            return;
        }

        if (CanFocus(fallback) && fallback!.Focus(FocusState.Programmatic))
        {
            return;
        }

        Root.Focus(FocusState.Programmatic);
    }

    private static bool CanFocus(Control? control) =>
        control is { IsLoaded: true, IsEnabled: true, Visibility: Visibility.Visible, IsTabStop: true };

    private bool _sized;

    private void OnFirstActivated(object sender, WindowActivatedEventArgs args)
    {
        _windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        // 窗口被激活时重新检测一次游戏进程（别的启动器可能启动 / 退出了游戏）。
        if (_windowActive)
        {
            _ = _viewModel.Home.RefreshGameProcessAsync();
        }

        UpdateWindowHidden();
        _occlusionMonitor?.Refresh();
        UpdateOcclusionPollTimer();
        ApplyVideoPause();
        // 系统会在激活时恢复上次保存的窗口摆放，覆盖构造期设置；延迟到恢复完成后再按 DPI 定尺寸。
        if (_sized)
        {
            return;
        }

        _sized = true;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(300);
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var hwnd = WindowNative.GetWindowHandle(this);
            var appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
            var scale = GetDpiForWindow(hwnd) / 96.0;
            appWindow.Resize(new Windows.Graphics.SizeInt32
            {
                Width = (int)Math.Round(1280 * scale),
                Height = (int)Math.Round(800 * scale),
            });
            ApplyMinimumVisibleSize(hwnd, appWindow);
        };
        timer.Start();
    }

    /// <summary>PreferredMinimum* 作用于含隐形调整边框的外框；按 DWM 可见边界补偿，使可见宽度下限达到目标值。</summary>
    private void ApplyMinimumVisibleSize(nint hwnd, AppWindow appWindow)
    {
        if (appWindow.Presenter is not OverlappedPresenter presenter)
        {
            return;
        }

        var outer = new Win32Rect();
        _ = GetWindowRect(hwnd, ref outer);
        var visible = new DwmRect();
        if (DwmGetWindowAttribute(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, ref visible, sizeof(int) * 4) != 0)
        {
            return;
        }

        var padX = Math.Max(0, (outer.Right - outer.Left) - (visible.Right - visible.Left));
        var padY = Math.Max(0, (outer.Bottom - outer.Top) - (visible.Bottom - visible.Top));
        // +10 覆盖系统对最小跟踪尺寸的取整损耗，保证可见下限不低于目标。
        presenter.PreferredMinimumWidth = 1650 + padX + 10;
        presenter.PreferredMinimumHeight = 1000 + padY;
    }

    /// <summary>窗口 / 任务栏图标；ico 随程序一起复制，缺失时回退到 exe 自带图标。</summary>
    private void TrySetWindowIcon()
    {
        try
        {
            var icon = Path.Combine(AppContext.BaseDirectory, "sparxie.ico");
            if (File.Exists(icon))
            {
                AppWindow.SetIcon(icon);
            }

            // 自绘标题栏左侧的图标（系统标题栏图标被 ExtendsContentIntoTitleBar 取代，需要自己放）。
            var png = Path.Combine(AppContext.BaseDirectory, "sparxie-64.png");
            if (File.Exists(png))
            {
                TitleBarIcon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(png));
            }
        }
        catch (Exception ex)
        {
            DesktopLog.Write("设置窗口图标失败", ex);
        }
    }

    /// <summary>“游戏启动后”设置为最小化时，游戏进入运行就把主窗口最小化。</summary>
    private void OnGameRunning()
    {
        if (_viewModel.Settings.CurrentAfterLaunch == AfterLaunchBehavior.Minimize
            && AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.Minimize();
        }
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        _occlusionPollTimer?.Stop();
        _occlusionPollTimer = null;
        _occlusionMonitor?.Dispose();
        _occlusionMonitor = null;
        ReleaseVideoPlayer();
        App.ReleaseSingleInstance();
        _viewModel.Home.FlushActivePlaytime();
        _viewModel.Profiles.Flush();
        _tray?.Dispose();
        await _launcher.DisposeAsync();
    }

    // ---- 关闭按钮行为：退出前确认 / 最小化到托盘 / 直接退出 ----

    private TrayIcon? _tray;
    private bool _forceClose;
    private bool _dialogOpen;

    /// <summary>托盘图标始终显示（与关闭行为无关）：启动时创建，退出时才移除。</summary>
    private void ApplyCloseBehavior()
    {
        _tray ??= new TrayIcon("Sparxie", ShowFromTray, ExitApplication, () =>
            _viewModel.Home.CanToggleZzzLayoutMode
                ? ($"绝区零：{_viewModel.Home.ZzzLayoutModeLabel}", () => _viewModel.Home.ToggleZzzLayoutModeCommand.Execute(null))
                : null);
        _tray.Show();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_forceClose)
        {
            return;
        }

        switch (_viewModel.Settings.CurrentCloseBehavior)
        {
            case CloseBehavior.Exit:
                return;
            case CloseBehavior.Tray:
                args.Cancel = true;
                HideToTray();
                return;
            default:
                args.Cancel = true;
                _ = ConfirmExitAsync();
                return;
        }
    }

    private void HideToTray()
    {
        // 隐藏窗口前必须有托盘图标，否则无法恢复（正常情况下图标一直都在，这里兜底）。
        ApplyCloseBehavior();
        AppWindow.Hide();
    }

    /// <summary>重复启动时由单实例通知调用：显示、还原并激活窗口。</summary>
    public void BringToFront() => ShowFromTray();

    private void ShowFromTray()
    {
        AppWindow.Show();
        // 只还原最小化的窗口：对最大化窗口调用 Restore 会把它缩回普通大小。
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }

        // 窗口可见但被别的窗口盖住时，Activate 不一定能提到前台，需要显式 SetForegroundWindow。
        Activate();
        SetForegroundWindow(WindowNative.GetWindowHandle(this));
    }

    private void ExitApplication()
    {
        _forceClose = true;
        App.ReleaseSingleInstance();
        _viewModel.Home.FlushActivePlaytime();
        _viewModel.Profiles.Flush();
        _tray?.Dispose();
        _tray = null;
        Close();
    }

    private async Task ConfirmExitAsync()
    {
        if (_dialogOpen || Content?.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        _dialogOpen = true;
        try
        {
            // 不自定义 MinHeight：加高后复选框方块与文字会上下错位；默认 32px 高，文字与方块对齐。
            var remember = new CheckBox { Content = "记住本次选择，下次不再询问", VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(10, 0, 0, 0) };
            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                RequestedTheme = DialogTheme.For(xamlRoot),
                Title = "退出 Sparxie？",
                Content = new StackPanel
                {
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "退出后会关闭启动器，已启动的游戏继续运行。",
                            TextWrapping = TextWrapping.Wrap,
                        },
                        remember,
                    },
                },
                PrimaryButtonText = "退出",
                SecondaryButtonText = "最小化到托盘",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            switch (await dialog.ShowAsync())
            {
                case ContentDialogResult.Primary:
                    Remember(remember, CloseBehavior.Exit);
                    ExitApplication();
                    break;
                case ContentDialogResult.Secondary:
                    Remember(remember, CloseBehavior.Tray);
                    HideToTray();
                    break;
            }
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    /// <summary>勾选“记住本次选择”时把选择写入设置（之后点关闭不再询问；可在应用设置里改回）。</summary>
    private void Remember(CheckBox remember, CloseBehavior choice)
    {
        if (remember.IsChecked == true)
        {
            _viewModel.Settings.CloseBehaviorIndex = (int)choice;
        }
    }

    private void OnScrimTapped(object sender, TappedRoutedEventArgs e) =>
        _viewModel.CloseSettingsCommand.Execute(null);

    private void TryConfigureWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        _titleBar = appWindow.TitleBar;
        _titleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        _titleBar.ButtonBackgroundColor = Colors.Transparent;
        _titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        ApplyTitleBarColors();

        if (appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = true;
            presenter.IsMaximizable = true;
            // 物理像素；避免拖拽过窄导致 Profile 表单与左栏挤压。
            presenter.PreferredMinimumWidth = 1650;
            presenter.PreferredMinimumHeight = 1000;
        }

        // AppWindow.Resize 使用物理像素；按 DPI 换算，保证逻辑尺寸恒为 1280x800。
        var scale = GetDpiForWindow(hwnd) / 96.0;
        appWindow.Resize(new Windows.Graphics.SizeInt32
        {
            Width = (int)Math.Round(1280 * scale),
            Height = (int)Math.Round(800 * scale),
        });
    }

    [System.Runtime.InteropServices.LibraryImport("User32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);

    [System.Runtime.InteropServices.LibraryImport("User32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);

    [System.Runtime.InteropServices.LibraryImport("User32.dll", EntryPoint = "GetWindowRect")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hwnd, ref Win32Rect rect);

    [System.Runtime.InteropServices.LibraryImport("Dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static partial int DwmGetWindowAttribute(nint hwnd, int attribute, ref DwmRect rect, int size);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct DwmRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
