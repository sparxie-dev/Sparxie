using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Sparxie.Desktop.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace Sparxie.Desktop.Views;

public sealed partial class PluginMarketPage : Page
{
    /// <summary>顶栏单行所需的最小宽度；窄于此值时自动折为两行。</summary>
    private const double WideTopBarMinWidth = 880;

    /// <summary>主从双栏所需的最小面板宽度；窄于此值时切为单栏 + 可返回详情页。</summary>
    private const double MasterDetailMinWidth = 960;

    private PluginMarketViewModel? _hookedMarket;
    private bool _syncingTab;

    public PluginMarketPage()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    public void FocusInitialControl() => BackButton.Focus(FocusState.Programmatic);

    private PluginMarketViewModel? Market => (DataContext as MainWindowViewModel)?.PluginMarket;

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (_hookedMarket is not null)
        {
            _hookedMarket.PropertyChanged -= OnMarketPropertyChanged;
            _hookedMarket = null;
        }

        if (Market is { } market)
        {
            _hookedMarket = market;
            market.PropertyChanged += OnMarketPropertyChanged;
            SyncSelectorBar(market.SelectedTab);
            UpdateMasterDetailColumns();
        }
    }

    private void OnMarketPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Market is not { } market)
        {
            return;
        }

        if (e.PropertyName == nameof(PluginMarketViewModel.SelectedTab))
        {
            SyncSelectorBar(market.SelectedTab);
        }
        else if (e.PropertyName == nameof(PluginMarketViewModel.SelectedItem))
        {
            DetailIconImage.Visibility = Visibility.Visible;
            DetailIconFallback.Visibility = market.SelectedItem?.HasIcon == true ? Visibility.Collapsed : Visibility.Visible;
            UpdateMasterDetailColumns();
        }
        else if (e.PropertyName is nameof(PluginMarketViewModel.IsNarrowLayout)
                 or nameof(PluginMarketViewModel.IsNarrowDetailOpen)
                 or nameof(PluginMarketViewModel.ShowDetailPane))
        {
            UpdateMasterDetailColumns();
        }
    }

    private void SyncSelectorBar(PluginMarketTab tab)
    {
        _syncingTab = true;
        try
        {
            TabSelector.SelectedItem = tab == PluginMarketTab.Installed ? InstalledTabItem : DiscoverTabItem;
        }
        finally
        {
            _syncingTab = false;
        }
    }

    private void OnTabSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingTab || Market is not { } market)
        {
            return;
        }

        market.SelectedTab = sender.SelectedItem == InstalledTabItem
            ? PluginMarketTab.Installed
            : PluginMarketTab.Discover;
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var wide = e.NewSize.Width >= WideTopBarMinWidth;
        Grid.SetRow(TabSelector, wide ? 0 : 1);
        Grid.SetColumn(TabSelector, wide ? 1 : 0);
        Grid.SetColumnSpan(TabSelector, 1);

        Grid.SetRow(SearchInput, wide ? 0 : 1);
        Grid.SetColumn(SearchInput, wide ? 2 : 1);
        Grid.SetColumnSpan(SearchInput, wide ? 1 : 3);
        SearchInput.HorizontalAlignment = wide ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        SearchInput.MinWidth = wide ? 240 : 0;
        SearchInput.MaxWidth = wide ? 320 : double.PositiveInfinity;
    }

    private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Market is { } market)
        {
            market.IsNarrowLayout = e.NewSize.Width < MasterDetailMinWidth;
        }

        UpdateMasterDetailColumns();
    }

    private void UpdateMasterDetailColumns()
    {
        var narrow = Market?.IsNarrowLayout == true;
        if (narrow)
        {
            ListColumnDefinition.Width = new GridLength(1, GridUnitType.Star);
            DetailColumnDefinition.Width = new GridLength(0);
            Grid.SetColumn(DetailPane, 0);
            DetailPane.BorderThickness = new Thickness(0);
        }
        else
        {
            ListColumnDefinition.Width = new GridLength(1, GridUnitType.Star);
            DetailColumnDefinition.Width = Market?.HasSelectedItem == true ? new GridLength(420) : new GridLength(0);
            Grid.SetColumn(DetailPane, 1);
            DetailPane.BorderThickness = new Thickness(1, 0, 0, 0);
        }
    }

    private void OnCardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: PluginMarketItemViewModel item } && Market is { } market)
        {
            market.SelectItem(item, openDetailOnNarrow: true);
        }
    }

    private void OnPluginIconFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender is Image image)
        {
            image.Visibility = Visibility.Collapsed;
            if (image.Parent is Grid container)
            {
                foreach (var child in container.Children)
                {
                    if (child is FontIcon icon)
                    {
                        icon.Visibility = Visibility.Visible;
                    }
                }
            }
        }
    }

    private async void OnCopyHashClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string hash } button || string.IsNullOrWhiteSpace(hash))
        {
            return;
        }

        var package = new DataPackage();
        package.SetText(hash);
        Clipboard.SetContent(package);

        button.Content = "已复制";
        await Task.Delay(1500);
        if (button.Content as string == "已复制")
        {
            button.Content = "复制";
        }
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is ButtonBase)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }
}
