using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Sparxie.Desktop.Services;
using Sparxie.Desktop.ViewModels;
using Sparxie.Infrastructure.Update;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace Sparxie.Desktop.Views;

public sealed partial class UpdateWindow : Window
{
    private readonly UpdateViewModel _viewModel;
    private bool _changelogLoaded;

    public UpdateWindow(UpdateViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        RootGrid.DataContext = viewModel;
        viewModel.RequestClose += Close;
        viewModel.ConfirmRestartWhileGameRunning += ConfirmRestartWhileGameRunningAsync;
        Closed += OnClosed;

        ConfigureWindow();
    }

    private void ConfigureWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(UpdateTitleBar);
        appWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        appWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        appWindow.TitleBar.ButtonForegroundColor = Colors.White;
        appWindow.TitleBar.ButtonHoverForegroundColor = Colors.White;
        appWindow.TitleBar.ButtonPressedForegroundColor = Colors.White;

        var iconPath = Path.Combine(AppContext.BaseDirectory, "sparxie.ico");
        if (File.Exists(iconPath))
        {
            appWindow.SetIcon(iconPath);
        }

        var scale = GetDpiForWindow(hwnd) / 96.0;
        var logicalWidth = _viewModel.HasUpdate ? 920 : 640;
        var logicalHeight = 620;
        var w = (int)Math.Round(logicalWidth * scale);
        var h = (int)Math.Round(logicalHeight * scale);

        var workArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Nearest).WorkArea;
        w = Math.Min(w, (int)(workArea.Width * 0.92));
        h = Math.Min(h, (int)(workArea.Height * 0.9));
        var x = workArea.X + (workArea.Width - w) / 2;
        var y = workArea.Y + (workArea.Height - h) / 2;
        appWindow.MoveAndResize(new RectInt32(x, y, w, h));
    }

    private async void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        if (_changelogLoaded)
        {
            return;
        }

        _changelogLoaded = true;
        await LoadChangelogAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// WebView2 优先加载本地 HTML；若缺失运行时、初始化异常或超时（3 秒），无缝回退轻量原生 Markdown 视图。
    /// </summary>
    private async Task LoadChangelogAsync()
    {
        try
        {
            var initTask = ChangelogWebView.EnsureCoreWebView2Async().AsTask();
            var completed = await Task.WhenAny(initTask, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(true);
            if (completed != initTask)
            {
                throw new TimeoutException("WebView2 初始化超时。");
            }

            await initTask.ConfigureAwait(true);
            var core = ChangelogWebView.CoreWebView2;
            if (core is null)
            {
                throw new InvalidOperationException("CoreWebView2 不可用。");
            }

            core.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Dark;
            core.NewWindowRequested -= OnWebViewNewWindowRequested;
            core.NewWindowRequested += OnWebViewNewWindowRequested;
            core.DOMContentLoaded -= OnWebViewDomContentLoaded;
            core.DOMContentLoaded += OnWebViewDomContentLoaded;

            var html = MarkdownToHtmlConverter.ConvertToHtmlDocument(_viewModel.ChangelogMarkdown, darkTheme: true);
            ChangelogWebView.NavigateToString(html);
        }
        catch (Exception ex)
        {
            DesktopLog.Write("WebView2 不可用，自动回退轻量 Markdown 渲染", ex);
            ShowFallbackMarkdown();
        }
    }

    private void OnWebViewDomContentLoaded(CoreWebView2 sender, CoreWebView2DOMContentLoadedEventArgs args)
    {
        LoadingPanel.Visibility = Visibility.Collapsed;
        FallbackMarkdownView.Visibility = Visibility.Collapsed;
        ChangelogWebView.Visibility = Visibility.Visible;
    }

    private void OnWebViewNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            _ = Launcher.LaunchUriAsync(uri);
        }
    }

    private void ShowFallbackMarkdown()
    {
        LoadingPanel.Visibility = Visibility.Collapsed;
        ChangelogWebView.Visibility = Visibility.Collapsed;
        FallbackMarkdownView.Render(_viewModel.ChangelogMarkdown);
        FallbackMarkdownView.Visibility = Visibility.Visible;
    }

    private async Task<bool> ConfirmRestartWhileGameRunningAsync()
    {
        if (RootGrid.XamlRoot is not { } xamlRoot)
        {
            return true;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "重启 Sparxie 以完成更新？",
            Content = new TextBlock
            {
                Text = "当前有游戏正在运行。重启启动器不会关闭已启动的游戏，新版本将在下次启动游戏时生效。",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "立即重启",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private void OpenReleasePageClick(object sender, RoutedEventArgs e)
    {
        if (Uri.TryCreate(_viewModel.ReleasePageUrl, UriKind.Absolute, out var uri))
        {
            _ = Launcher.LaunchUriAsync(uri);
        }
    }

    private void OpenManualDownloadClick(object sender, RoutedEventArgs e)
    {
        if (Uri.TryCreate(_viewModel.ManualDownloadUrl, UriKind.Absolute, out var uri))
        {
            _ = Launcher.LaunchUriAsync(uri);
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _viewModel.CancelIfRunning();
        _viewModel.RequestClose -= Close;
        _viewModel.ConfirmRestartWhileGameRunning -= ConfirmRestartWhileGameRunningAsync;
    }

    [LibraryImport("User32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);
}
