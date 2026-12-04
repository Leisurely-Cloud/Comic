using Comic.WinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using PointerUpdateKind = Microsoft.UI.Input.PointerUpdateKind;

namespace Comic.WinUI.Views;

public sealed partial class ShellPage : Page
{
    public ShellViewModel ViewModel { get; private set; } = null!;

    public ShellPage()
    {
        InitializeComponent();
        ContentFrame.Navigated += OnContentFrameNavigated;
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        Loaded += OnLoaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        if (e.Parameter is ShellViewModel vm)
        {
            ViewModel = vm;
        }
        base.OnNavigatedTo(e);
    }

    private async void OnLoaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        try
        {
            await ViewModel.EnsureBackendRunningAsync();
            if (ContentFrame.Content is null) NavigateToPage("download");
        }
        catch
        {
            // Backend startup failure is already handled by ViewModel
        }
    }

    private void OnNavigationItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is NavigationViewItem item && item.Tag is string tag)
        {
            NavigateToPage(tag);
        }
    }

    public void NavigateToPage(string tag, string? taskId = null)
    {
        var pageType = tag switch
        {
            "download" => typeof(DownloadPage),
            "tasks" => typeof(DownloadPage),
            "ranking" => typeof(RankingPage),
            "weekly" => typeof(WeeklyPicksPage),
            "updates" => typeof(UpdateCenterPage),
            "library" => typeof(LibraryPage),
            "favorites" => typeof(FavoritesPage),
            "settings" => typeof(SettingsPage),
            _ => typeof(DownloadPage),
        };

        var transition = new Microsoft.UI.Xaml.Media.Animation.SlideNavigationTransitionInfo
        {
            Effect = Microsoft.UI.Xaml.Media.Animation.SlideNavigationTransitionEffect.FromRight
        };
        object? parameter = tag == "tasks"
            ? taskId is null ? DownloadPageNavigationTarget.Tasks : new DownloadTaskNavigation(taskId)
            : null;
        ContentFrame.Navigate(pageType, parameter, transition);
    }

    public void NavigateToPageWithUrl(string tag, string url)
    {
        var pageType = tag switch
        {
            "download" => typeof(DownloadPage),
            "tasks" => typeof(DownloadPage),
            "ranking" => typeof(RankingPage),
            "weekly" => typeof(WeeklyPicksPage),
            "updates" => typeof(UpdateCenterPage),
            "library" => typeof(LibraryPage),
            "favorites" => typeof(FavoritesPage),
            "settings" => typeof(SettingsPage),
            _ => typeof(DownloadPage),
        };

        var transition = new Microsoft.UI.Xaml.Media.Animation.SlideNavigationTransitionInfo
        {
            Effect = Microsoft.UI.Xaml.Media.Animation.SlideNavigationTransitionEffect.FromRight
        };
        ContentFrame.Navigate(pageType, url, transition);

        // Select the corresponding menu item
        foreach (var item in AppNavigationView.MenuItems)
        {
            if (item is NavigationViewItem navItem && navItem.Tag is string navTag && navTag == tag)
            {
                AppNavigationView.SelectedItem = navItem;
                break;
            }
        }
    }

    internal void SetReaderNavigationHidden(bool hidden) => AppNavigationView.IsPaneVisible = !hidden;

    internal void OpenLaunchedArchive(string path)
    {
        // Use the regular library page as Back only when the shell has no previous workspace.
        if (ContentFrame.Content is null)
            ContentFrame.Navigate(typeof(LibraryPage), null, new Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo());
        ContentFrame.Navigate(typeof(ReaderPage), new ReaderNavigationArgs(null, null, path),
            new Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo());
    }

    public void NavigateToDownloadTasks() => NavigateToPage("tasks");

    internal void OpenDownloadBatch(IReadOnlyList<string>? taskIds)
    {
        if (taskIds is { Count: > 0 })
            ContentFrame.Navigate(typeof(DownloadPage), new DownloadBatchNavigation(taskIds));
        else
            NavigateToDownloadTasks();
    }

    internal void RequestBatchImport()
    {
        if (XamlRoot is { } root && Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root)
            .Any(popup => popup.IsOpen && popup.Child is not ToolTip)) return;
        if (ContentFrame.Content is DownloadPage page && page.IsLoaded)
            _ = page.ShowBatchImportAsync();
        else
            ContentFrame.Navigate(typeof(DownloadPage), DownloadPageNavigationTarget.BatchImport);
    }

    private void OnContentFrameNavigated(object sender, NavigationEventArgs e)
    {
        AppNavigationView.IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed;
        var tag = e.SourcePageType == typeof(DownloadPage) && e.Parameter is (DownloadPageNavigationTarget.Tasks or DownloadTaskNavigation or DownloadBatchNavigation) ? "tasks"
            : e.SourcePageType == typeof(DownloadPage) ? "download"
            : e.SourcePageType == typeof(RankingPage) ? "ranking"
            : e.SourcePageType == typeof(WeeklyPicksPage) ? "weekly"
            : e.SourcePageType == typeof(UpdateCenterPage) ? "updates"
            : e.SourcePageType == typeof(LibraryPage) ? "library"
            : e.SourcePageType == typeof(FavoritesPage) ? "favorites"
            : e.SourcePageType == typeof(SettingsPage) ? "settings"
            : string.Empty;
        if (!string.IsNullOrWhiteSpace(tag)) SelectNavigationItem(tag);
    }

    public bool TryNavigateBack()
    {
        if (!ContentFrame.CanGoBack) return false;
        ContentFrame.GoBack();
        return true;
    }

    public bool TryNavigateForward()
    {
        if (!ContentFrame.CanGoForward) return false;
        ContentFrame.GoForward();
        return true;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var updateKind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        var handled = updateKind switch
        {
            PointerUpdateKind.XButton1Pressed => TryNavigateBack(),
            PointerUpdateKind.XButton2Pressed => TryNavigateForward(),
            _ => false,
        };
        if (handled) e.Handled = true;
    }

    public void SelectNavigationItem(string tag)
    {
        foreach (var item in AppNavigationView.MenuItems)
        {
            if (item is NavigationViewItem navItem && navItem.Tag is string navTag && navTag == tag)
            {
                AppNavigationView.SelectedItem = navItem;
                return;
            }
        }
    }
}
