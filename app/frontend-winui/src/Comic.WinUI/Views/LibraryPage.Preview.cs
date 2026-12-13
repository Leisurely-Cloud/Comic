using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Comic.WinUI.Services;
using Comic.WinUI.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace Comic.WinUI.Views;

public sealed partial class LibraryPage
{
    private readonly DataTemplate _coverListTemplate;
    private ContentDialog? _previewDialog;

    private ApplicationSettingsService LibrarySettings =>
        ((App)Application.Current).Services.GetRequiredService<ApplicationSettingsService>();

    private void ApplyLibraryListMode(bool compact)
    {
        CompactListButton.IsChecked = compact;
        LibraryItemsView.ItemTemplate = compact
            ? (DataTemplate)Resources["CompactLibraryItemTemplate"]
            : _coverListTemplate;
    }

    private void OnCompactListClick(object sender, RoutedEventArgs e)
    {
        try { LibrarySettings.UpdateLibraryCompactList(CompactListButton.IsChecked == true); }
        catch (Exception ex) { ViewModel.PageError = $"保存列表设置失败：{ex.Message}"; }
        ApplyLibraryListMode(LibrarySettings.LibraryCompactList);
    }

    private async void OnPreviewClick(object sender, RoutedEventArgs e) =>
        await ShowLibraryPreviewAsync(ViewModel.SelectedItem);

    private async void OnLibraryListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Space) return;
        for (var original = e.OriginalSource as DependencyObject;
             original is not null && original != LibraryItemsView;
             original = VisualTreeHelper.GetParent(original))
        {
            if (original is ButtonBase) return;
            if (original is not ListViewItem container) continue;
            e.Handled = true;
            if (LibraryItemsView.ItemFromContainer(container) is LibraryItemViewModel item)
            {
                ViewModel.SelectedItem = item;
                await ShowLibraryPreviewAsync(item);
            }
            return;
        }
    }

    private async Task ShowLibraryPreviewAsync(LibraryItemViewModel? selected)
    {
        if (selected is not { IsAvailable: true } || ViewModel.IsLoading || _previewDialog is not null || !CanAcceptArchiveDrop) return;
        using var archiveBlock = BlockArchiveInput();
        var viewModel = ViewModel;
        var books = viewModel.Items.ToArray();
        var bookIndex = Array.IndexOf(books, selected);
        if (bookIndex < 0) return;

        var title = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var image = new Image { Stretch = Stretch.Uniform, Height = Math.Clamp(XamlRoot.Size.Height * 0.44, 150, 440) };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var previous = new Button { Content = "上一张" };
        var next = new Button { Content = "下一张" };
        var pages = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        pages.Children.Add(previous);
        pages.Children.Add(next);
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(title);
        panel.Children.Add(pages);
        panel.Children.Add(image);
        panel.Children.Add(status);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "快速试读",
            Content = panel,
            PrimaryButtonText = "正式阅读",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
        };

        string[] pagePaths = [];
        var pageIndex = 0;
        CancellationTokenSource? activeLoad = null;
        _previewDialog = dialog;

        previous.Click += async (_, _) => await ChangePageAsync(-1);
        next.Click += async (_, _) => await ChangePageAsync(1);
        dialog.Opened += async (_, _) => await LoadPageAsync(loadBook: true);
        dialog.Closing += (_, _) => activeLoad?.Cancel();
        dialog.PreviewKeyDown += async (_, args) =>
        {
            switch (args.Key)
            {
                case VirtualKey.Left:
                case VirtualKey.Right:
                    args.Handled = true;
                    await ChangePageAsync(args.Key == VirtualKey.Left ? -1 : 1);
                    break;
                case VirtualKey.Up:
                case VirtualKey.Down:
                    args.Handled = true;
                    var index = bookIndex + (args.Key == VirtualKey.Up ? -1 : 1);
                    if (index < 0 || index >= books.Length) return;
                    bookIndex = index;
                    await LoadPageAsync(loadBook: true);
                    break;
            }
        };

        try
        {
            var result = await dialog.ShowAsync();
            if (_archivePageActive && ReferenceEquals(ViewModel, viewModel) &&
                result == ContentDialogResult.Primary)
            {
                var book = books[bookIndex];
                viewModel.SelectedItem = viewModel.Items.Contains(book) ? book : viewModel.SelectedItem;
                Frame.Navigate(typeof(ReaderPage), book.RootDir);
            }
        }
        catch (Exception ex)
        {
            if (_archivePageActive) viewModel.PageError = $"打开试读失败：{ex.Message}";
        }
        finally
        {
            activeLoad?.Cancel();
            _previewDialog = null;
        }

        Task ChangePageAsync(int direction)
        {
            var index = pageIndex + direction;
            if (index < 0 || index >= pagePaths.Length) return Task.CompletedTask;
            pageIndex = index;
            return LoadPageAsync(loadBook: false);
        }

        async Task LoadPageAsync(bool loadBook)
        {
            activeLoad?.Cancel();
            using var request = new CancellationTokenSource();
            activeLoad = request;
            var token = request.Token;
            var book = books[bookIndex];
            if (loadBook)
            {
                pagePaths = [];
                pageIndex = 0;
            }

            title.Text = $"{book.Title}  ·  {bookIndex + 1}/{books.Length}";
            image.Source = null;
            status.Text = "正在加载本地图片…";
            previous.IsEnabled = false;
            next.IsEnabled = false;

            try
            {
                if (loadBook)
                {
                    var paths = await viewModel.GetPreviewPagesAsync(book.RootDir, token);
                    token.ThrowIfCancellationRequested();
                    pagePaths = paths;
                }

                if (pagePaths.Length == 0)
                {
                    status.Text = "这本漫画没有可试读的本地图片。";
                    return;
                }

                var bytes = await viewModel.GetPreviewImageAsync(pagePaths[pageIndex], token);
                using var stream = new MemoryStream(bytes);
                using var imageStream = stream.AsRandomAccessStream();
                var bitmap = new BitmapImage { DecodePixelWidth = 840 };
                await bitmap.SetSourceAsync(imageStream);
                token.ThrowIfCancellationRequested();
                image.Source = bitmap;
                status.Text = $"第 {pageIndex + 1} 张 / 共 {pagePaths.Length} 张 · ←/→ 翻页，↑/↓ 换书";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception)
            {
                if (!token.IsCancellationRequested)
                    status.Text = "无法读取这张本地图片。";
            }
            finally
            {
                if (ReferenceEquals(activeLoad, request))
                {
                    next.IsEnabled = !token.IsCancellationRequested && pageIndex + 1 < pagePaths.Length;
                    previous.IsEnabled = !token.IsCancellationRequested && pageIndex > 0;
                    activeLoad = null;
                }
            }
        }
    }
}
