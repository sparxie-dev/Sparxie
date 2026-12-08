using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sparxie.Contracts.Models;
using Sparxie.Desktop.Services;
using Sparxie.Desktop.ViewModels;
using Sparxie.Infrastructure.Processes;
using Sparxie.Infrastructure.Zzz;

namespace Sparxie.Desktop.Views;

public sealed partial class ProfileManagerPage : Page
{
    public ProfileManagerPage()
    {
        InitializeComponent();

        // 输入框默认在“失去焦点”时才把文字写回；直接点配置标签时，选中项会先于失焦变化，
        // 输入框里还没提交的文字就丢了（路径尤其明显）。标签按下的瞬间先把焦点移到标签栏上，让输入框先提交。
        ProfileTabs.AddHandler(PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnTabsPointerPressed), true);
    }

    private void OnTabsPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) =>
        ProfileTabs.Focus(FocusState.Pointer);

    public void FocusInitialControl() => BackButton.Focus(FocusState.Programmatic);

    private ProfileManagerViewModel? Profiles => (DataContext as MainWindowViewModel)?.Profiles;

    /// <summary>两栏所需的最小面板宽度：左栏 380 + 间距 16 + 右栏（帧率档位映射一行最宽）约 540 + 左右内边距 40。</summary>
    private const double TwoColumnMinWidth = 980;

    /// <summary>原神 / 星铁设置页的响应式布局：够宽时 380 | * 两栏，窄了右栏（帧率、触控 UI 缩放）折到左栏下面。</summary>
    private void HoyoGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var wide = e.NewSize.Width >= TwoColumnMinWidth;
        HoyoLeftColumnDefinition.Width = wide ? new GridLength(380) : new GridLength(1, GridUnitType.Star);
        HoyoRightColumnDefinition.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(HoyoRightColumn, wide ? 1 : 0);
        Grid.SetRow(HoyoRightColumn, wide ? 0 : 1);
    }

    private void AddProfileClick(object sender, RoutedEventArgs e) => Profiles?.NewCommand.Execute(null);

    private void CopyProfileClick(object sender, RoutedEventArgs e) => Profiles?.CopyCommand.Execute(null);

    /// <summary>MenuFlyout 不在可视树内、绑定取不到页面上下文，打开时按当前配置数决定是否显示“删除”。</summary>
    private void MoreMenuOpening(object? sender, object e) =>
        DeleteMenuItem.Visibility = Profiles?.HasMultiple == true ? Visibility.Visible : Visibility.Collapsed;

    private async void DeleteProfileClick(object sender, RoutedEventArgs e)
    {
        if (Profiles is not { SelectedProfile: { } selected } profiles)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = DialogTheme.For(XamlRoot),
            Title = "删除此配置？",
            Content = $"将删除“{selected.DisplayName}”，此操作不可撤销。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        profiles.DeleteCommand.Execute(null);
    }

    /// <summary>按回车 = 编辑完成：把焦点移走，文本框随之把文字写回（WinUI 的文本框没有 editingFinished，失焦就是它）。</summary>
    private void CommitOnEnter(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            Microsoft.UI.Xaml.Input.FocusManager.TryMoveFocus(Microsoft.UI.Xaml.Input.FocusNavigationDirection.Next);
            e.Handled = true;
        }
    }

    private async void AutoFindExecutableClick(object sender, RoutedEventArgs e)
    {
        if (Profiles is not { } profiles)
        {
            return;
        }

        var button = sender as Button;
        if (button is not null)
        {
            button.IsEnabled = false; // 查找要读注册表和扫目录，期间防止重复点击
        }

        try
        {
            var outcome = await profiles.AutoFindExecutableAsync();
            if (outcome.Choices.Count > 0 && await ChooseExecutableAsync(outcome.Choices) is { } chosen)
            {
                profiles.ApplyAutoFindChoice(chosen);
            }
        }
        finally
        {
            if (button is not null)
            {
                button.IsEnabled = true;
            }
        }
    }

    private string? ServerLabelFor(string path) =>
        Profiles is { SelectedProfile: { } editing } && editing.Game.BuiltIn is { } builtIn ? ServerLabelDetector.Detect(builtIn, path, new CurrentUserGameRegistry()) : null;

    /// <summary>找到多个安装时弹窗让用户选一个（默认选中排在最前的，国服优先）；取消返回 null。</summary>
    private async Task<AutoFindChoice?> ChooseExecutableAsync(
        IReadOnlyList<AutoFindChoice> choices)
    {
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 360 };
        foreach (var choice in choices)
        {
            list.Items.Add(new ListViewItem
            {
                Tag = choice,
                Content = new StackPanel
                {
                    Spacing = 2,
                    Padding = new Thickness(0, 6, 0, 6),
                    Children =
                    {
                        new TextBlock
                        {
                            Text = ServerLabelFor(choice.Path) is { } server ? $"{server} · {choice.Path}" : choice.Path,
                            TextWrapping = TextWrapping.Wrap,
                        },
                        new TextBlock
                        {
                            Text = choice.Usage is { } usage ? $"{choice.Source} · {usage}" : choice.Source,
                            FontSize = 12,
                            Opacity = 0.7,
                            TextWrapping = TextWrapping.Wrap,
                        },
                    },
                },
            });
        }

        list.SelectedIndex = 0;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = DialogTheme.For(XamlRoot),
            Title = "找到多个安装，选择一个",
            Content = list,
            PrimaryButtonText = "使用所选",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return null;
        }

        return (list.SelectedItem as ListViewItem)?.Tag as AutoFindChoice;
    }

    private async void BrowseExecutableClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is not MainWindowViewModel viewModel
                || viewModel.Profiles.SelectedProfile is not { } profile
                || App.MainWindow is not { } window)
            {
                return;
            }

            // Windows App SDK 的选择器：管理员权限运行时也能用（UWP 的 Windows.Storage.Pickers 不行）。
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.ComputerFolder,
                ViewMode = Microsoft.Windows.Storage.Pickers.PickerViewMode.List,
            };
            picker.FileTypeFilter.Add(".exe");

            var file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            // 文件名不在白名单里时不再弹框：照常填入，路径下方的内联提示（PathHint）会说明可用的文件名，和手动输入一致。
            profile.ExecutablePath = file.Path;
        }
        catch (Exception ex)
        {
            DesktopLog.Write("选择游戏 EXE 失败", ex);
            await ShowMessageAsync($"选择文件失败：{ex.Message}");
        }
    }

    private void RefreshZzzAccountsClick(object sender, RoutedEventArgs e)
    {
        Profiles?.RefreshZzzAccounts();
        Profiles?.RefreshZzzLayoutPresets();
    }

    private void SaveZzzLayoutPresetClick(object sender, RoutedEventArgs e) =>
        Profiles?.SaveSelectedZzzAccountToLibrary();

    private async void ApplyZzzPresetClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.Tag is not ZzzLayoutPreset preset
                || Profiles is not { SelectedZzzAccount: { } account } profiles)
            {
                return;
            }

            if (!await ConfirmZzzOverwriteAsync(
                title: "应用移动端布局预设？",
                sourceDescription: $"{preset.ResolutionText} ({preset.AspectRatioLabel}) 预设",
                keyCount: preset.Package.Layout.Count,
                targetUid: account.Uid,
                primaryButtonText: "应用"))
            {
                return;
            }

            profiles.ApplyZzzPresetToSelectedAccount(preset);
        }
        catch (Exception ex)
        {
            DesktopLog.Write("应用绝区零布局预设失败", ex);
            await ShowMessageAsync("移动端自定义布局", $"应用失败：{ex.Message}");
        }
    }

    private async void ExportZzzPresetClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.Tag is not ZzzLayoutPreset preset
                || Profiles is not { } profiles
                || App.MainWindow is not { } window)
            {
                return;
            }

            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"zzz-mobile-layout-{preset.ResolutionKey}",
            };
            picker.FileTypeChoices.Add("JSON 布局文件", [".json"]);

            var file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return;
            }

            profiles.ExportZzzPreset(preset, file.Path);
        }
        catch (Exception ex)
        {
            DesktopLog.Write("导出绝区零布局预设失败", ex);
            await ShowMessageAsync("移动端自定义布局", $"导出失败：{ex.Message}");
        }
    }

    private async void DeleteZzzPresetClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.Tag is not ZzzLayoutPreset preset
                || Profiles is not { } profiles)
            {
                return;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = DialogTheme.For(XamlRoot),
                Title = "删除布局预设？",
                Content = $"将删除跨配置布局库中的 {preset.ResolutionText} ({preset.AspectRatioLabel}) 预设，不会影响游戏内已有的账号配置。",
                PrimaryButtonText = "删除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            profiles.DeleteZzzPreset(preset);
        }
        catch (Exception ex)
        {
            DesktopLog.Write("删除绝区零布局预设失败", ex);
            await ShowMessageAsync("移动端自定义布局", $"删除失败：{ex.Message}");
        }
    }

    private async void ExportZzzLayoutClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Profiles is not { SelectedZzzAccount: { } account } profiles
                || App.MainWindow is not { } window)
            {
                return;
            }

            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"zzz-mobile-layout-{account.Uid}",
            };
            picker.FileTypeChoices.Add("JSON 布局文件", [".json"]);

            var file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return;
            }

            profiles.ExportSelectedZzzLayout(file.Path);
        }
        catch (Exception ex)
        {
            DesktopLog.Write("导出绝区零移动端布局失败", ex);
            await ShowMessageAsync("移动端自定义布局", $"导出失败：{ex.Message}");
        }
    }

    private async void ImportZzzLayoutClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Profiles is not { SelectedZzzAccount: { } account } profiles
                || App.MainWindow is not { } window)
            {
                return;
            }

            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                ViewMode = Microsoft.Windows.Storage.Pickers.PickerViewMode.List,
            };
            picker.FileTypeFilter.Add(".json");

            var file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            var package = profiles.PreviewImportZzzLayout(file.Path);
            if (package is null)
            {
                return;
            }

            var sourceDescription = string.IsNullOrEmpty(package.SourceUid)
                ? "所选布局"
                : $"所选布局（来源 UID {package.SourceUid}）";
            if (!await ConfirmZzzOverwriteAsync(
                title: "覆盖移动端自定义布局？",
                sourceDescription: sourceDescription,
                keyCount: package.Layout.Count,
                targetUid: account.Uid,
                primaryButtonText: "覆盖"))
            {
                return;
            }

            profiles.ApplyImportedZzzLayout(package);
        }
        catch (Exception ex)
        {
            DesktopLog.Write("导入绝区零移动端布局失败", ex);
            await ShowMessageAsync("移动端自定义布局", $"导入失败：{ex.Message}");
        }
    }

    private async Task<bool> ConfirmZzzOverwriteAsync(
        string title,
        string sourceDescription,
        int keyCount,
        string targetUid,
        string primaryButtonText)
    {
        var contentText =
            $"即将把{sourceDescription}中的 {keyCount} 个移动端布局键合并覆盖到 UID {targetUid}。\n\n" +
            "同文件内其余账号本地数据会保持不变，覆盖前会自动在同目录生成 .sparxie.bak 备份。";
        if (GameProcessDetector.IsGameRunning(GameType.ZenlessZoneZero))
        {
            contentText += "\n\n注意：检测到绝区零正在运行，建议先关闭游戏再覆盖，否则游戏退出时可能回写旧配置。";
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = DialogTheme.For(XamlRoot),
            Title = title,
            Content = contentText,
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task ShowMessageAsync(string message) =>
        await ShowMessageAsync("游戏 EXE", message);

    private async Task ShowMessageAsync(string title, string message)
    {
        try
        {
            await new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = DialogTheme.For(XamlRoot),
                Title = title,
                Content = message,
                CloseButtonText = "知道了",
            }.ShowAsync();
        }
        catch (Exception ex)
        {
            DesktopLog.Write("显示提示对话框失败", ex);
        }
    }
}
