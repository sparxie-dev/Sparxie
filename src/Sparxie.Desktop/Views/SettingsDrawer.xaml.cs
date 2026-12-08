using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Sparxie.Desktop.Services;
using Sparxie.Desktop.ViewModels;

namespace Sparxie.Desktop.Views;

public sealed partial class SettingsDrawer : UserControl
{
    public SettingsDrawer()
    {
        InitializeComponent();

        // “关于”里的大图标；文件缺失时不显示（不影响其余设置项）。
        var png = Path.Combine(AppContext.BaseDirectory, "sparxie-256.png");
        if (File.Exists(png))
        {
            AboutIcon.Source = new BitmapImage(new Uri(png));
        }
    }

    public void UpdateWidth(double windowWidth)
    {
        var width = SettingsPanelState.ComputeDrawerWidth(windowWidth);
        DrawerBorder.Width = width;
        var fullBleed = windowWidth > 0 && width >= windowWidth;
        DrawerBorder.CornerRadius = fullBleed ? new CornerRadius(0) : new CornerRadius(20, 0, 0, 20);
        DrawerContent.Padding = windowWidth > 0 && windowWidth < SettingsPanelState.NarrowWindowThreshold && width < 420
            ? new Thickness(16, 76, 16, 20)
            : new Thickness(28, 76, 28, 28);
    }

    public void FocusInitialControl() => CloseButton.Focus(FocusState.Programmatic);

    private async void PickCustomBackgroundClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel || App.MainWindow is not { } window)
        {
            return;
        }

        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.PicturesLibrary,
                ViewMode = Microsoft.Windows.Storage.Pickers.PickerViewMode.Thumbnail,
            };
            foreach (var extension in GameBackgroundService.SupportedCustomExtensions)
            {
                picker.FileTypeFilter.Add(extension);
            }

            if (await picker.PickSingleFileAsync() is { Path.Length: > 0 } file)
            {
                viewModel.Settings.CustomBackgroundPath = file.Path;
            }
        }
        catch (Exception ex)
        {
            DesktopLog.Write("选择本地背景失败", ex);
        }
    }

    /// <summary>拖放导入：把 .zip 或文件夹拖到“第三方游戏插件”卡片上。只导入、不启用，之后仍要确认。</summary>
    private void PluginDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "导入插件（.zip 或文件夹）";
            e.DragUIOverride.IsGlyphVisible = false;
        }
        else
        {
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
        }
    }

    private async void PluginDrop(object sender, DragEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel
            || !e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
        {
            return;
        }

        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var picked = Services.PluginDropFilter.Pick(items.Select(item => item.Path));
            // 拖放回调要尽快结束：真正的导入（可能弹确认框）在释放 deferral 之后再做。
            deferral.Complete();
            deferral = null;
            if (picked.Accepted.Count == 0)
            {
                viewModel.Settings.Plugins.ReportDropProblem(picked);
                return;
            }

            foreach (var path in picked.Accepted)
            {
                await viewModel.Settings.Plugins.ImportAsync(path);
            }

            if (picked.Rejected.Count > 0 || picked.TooMany)
            {
                viewModel.Settings.Plugins.ReportDropProblem(picked);
            }
        }
        finally
        {
            deferral?.Complete();
        }
    }

    private async void ImportPluginZipClick(object sender, RoutedEventArgs e) =>
        await ImportPluginAsync(async windowId =>
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(windowId)
            {
                SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.Downloads,
            };
            picker.FileTypeFilter.Add(".zip");
            return (await picker.PickSingleFileAsync())?.Path;
        });

    private async void ImportPluginFolderClick(object sender, RoutedEventArgs e) =>
        await ImportPluginAsync(async windowId =>
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(windowId)
            {
                SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.Downloads,
            };
            return (await picker.PickSingleFolderAsync())?.Path;
        });

    private async Task ImportPluginAsync(Func<Microsoft.UI.WindowId, Task<string?>> pick)
    {
        if (DataContext is not MainWindowViewModel viewModel || App.MainWindow is not { } window)
        {
            return;
        }

        try
        {
            if (await pick(window.AppWindow.Id) is { Length: > 0 } path)
            {
                await viewModel.Settings.Plugins.ImportAsync(path);
            }
        }
        catch (Exception ex)
        {
            DesktopLog.Write("选择插件失败", ex);
            viewModel.Settings.Plugins.ReportPickerProblem(ex.Message);
        }
    }
}
