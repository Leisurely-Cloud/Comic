using System.Collections.ObjectModel;
using Comic.WinUI.Services;
using Comic.WinUI.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace Comic.WinUI.Views;

public sealed partial class UpdateCenterPage : Page
{
    public UpdateCenterPageViewModel ViewModel { get; }
    private bool _subscribed;
    private ContentDialog? _followDialog;

    public UpdateCenterPage()
    {
        ViewModel = ((App)Application.Current).Services.GetRequiredService<UpdateCenterPageViewModel>();
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.RefreshFollowList();
        if (_subscribed) return;
        _subscribed = true;
        ViewModel.OpenMangaRequested += OnOpenMangaRequested;
        ViewModel.OpenDownloadsRequested += OnOpenDownloadsRequested;
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _followDialog?.Hide();
        if (_subscribed)
        {
            _subscribed = false;
            ViewModel.OpenMangaRequested -= OnOpenMangaRequested;
            ViewModel.OpenDownloadsRequested -= OnOpenDownloadsRequested;
        }
        base.OnNavigatedFrom(e);
    }

    private async void OnManageFollowsClick(object sender, RoutedEventArgs e)
    {
        if (_followDialog is not null) return;

        var follows = new ObservableCollection<FollowedManga>(ViewModel.GetFollowedManga());
        var list = new ListView
        {
            ItemsSource = follows,
            DisplayMemberPath = nameof(FollowedManga.DisplayName),
            SelectionMode = ListViewSelectionMode.Single,
            MaxHeight = 320,
        };
        var message = new TextBlock
        {
            Text = follows.Count == 0 ? "可在我的书库的漫画详情中选择“关注更新”。" : string.Empty,
            TextWrapping = TextWrapping.Wrap,
        };
        var panel = new StackPanel { Spacing = 8, MinWidth = 320 };
        panel.Children.Add(message);
        panel.Children.Add(list);
        var dialog = new ContentDialog
        {
            Title = "管理关注",
            Content = panel,
            PrimaryButtonText = "取消关注",
            CloseButtonText = "完成",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is FollowedManga;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            if (list.SelectedItem is not FollowedManga manga) return;
            try
            {
                ViewModel.RemoveFollow(manga);
                follows.Remove(manga);
                message.Text = follows.Count == 0 ? "可在我的书库的漫画详情中选择“关注更新”。" : string.Empty;
            }
            catch (Exception ex)
            {
                message.Text = $"保存关注状态失败：{ex.Message}";
            }
        };

        _followDialog = dialog;
        try { await dialog.ShowAsync(); }
        finally { _followDialog = null; }
    }

    private void OnOpenMangaRequested(object? sender, string url) =>
        FindParent<ShellPage>(this)?.NavigateToPageWithUrl("download", url);

    private void OnOpenDownloadsRequested(object? sender, System.EventArgs e) =>
        FindParent<ShellPage>(this)?.NavigateToDownloadTasks();

    private static T? FindParent<T>(DependencyObject child) where T : DependencyObject
    {
        var parent = VisualTreeHelper.GetParent(child);
        while (parent is not null)
        {
            if (parent is T typed) return typed;
            parent = VisualTreeHelper.GetParent(parent);
        }
        return null;
    }
}
