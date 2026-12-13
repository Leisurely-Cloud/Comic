using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Comic.WinUI.Services;
using Comic.WinUI.Services.Native;
using Comic.WinUI.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Comic.WinUI.Views;

public sealed partial class ShellPage
{
    private ContentDialog? _quickLibraryDialog;

    private async void OnQuickLibraryClick(object sender, RoutedEventArgs e) => await ShowQuickLibraryAsync();

    private async void OnQuickLibraryShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ShowQuickLibraryAsync();
    }

    private async Task ShowQuickLibraryAsync()
    {
        if (_quickLibraryDialog is not null || XamlRoot is null) return;
        var services = ((App)Application.Current).Services;
        var backend = services.GetRequiredService<BackendClient>();
        var searchService = services.GetRequiredService<QuickLibrarySearch>();
        var input = new TextBox { PlaceholderText = "书名、作者、JM 编号或压缩包文件名" };
        AutomationProperties.SetName(input, "搜索本地漫画和最近打开的压缩包");
        var results = new ListView
        {
            MinHeight = 104,
            MaxHeight = 360,
            SelectionMode = ListViewSelectionMode.Single,
        };
        AutomationProperties.SetName(results, "本地漫画搜索结果");
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var tasks = new Button { Content = "查看下载任务", IsEnabled = false };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(input);
        panel.Children.Add(results);
        panel.Children.Add(status);
        panel.Children.Add(tasks);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "快速找书",
            Content = panel,
            PrimaryButtonText = "阅读",
            SecondaryButtonText = "打开目录",
            CloseButtonText = "关闭",
            IsPrimaryButtonEnabled = false,
            IsSecondaryButtonEnabled = false,
            DefaultButton = ContentDialogButton.Primary,
        };
        _quickLibraryDialog = dialog;
        CancellationTokenSource? search = null;
        var goToTasks = false;
        var openFromList = false;
        QuickLibraryMatch? Selected() => (results.SelectedItem as ListViewItem)?.Tag as QuickLibraryMatch;
        results.SelectionChanged += (_, _) =>
        {
            var selected = Selected();
            dialog.IsPrimaryButtonEnabled = selected?.IsAvailable == true;
            dialog.IsSecondaryButtonEnabled = selected?.IsAvailable == true;
            tasks.IsEnabled = selected?.MangaId is { Length: > 0 };
        };
        results.DoubleTapped += (_, _) =>
        {
            if (Selected()?.IsAvailable != true) return;
            openFromList = true;
            dialog.Hide();
        };
        tasks.Click += (_, _) =>
        {
            goToTasks = Selected() is not null;
            if (goToTasks) dialog.Hide();
        };
        dialog.Opened += async (_, _) =>
        {
            input.Focus(FocusState.Programmatic);
            await FindAsync(debounce: false);
        };
        dialog.Closing += (_, _) => search?.Cancel();
        dialog.SecondaryButtonClick += async (_, args) =>
        {
            if (Selected() is not { IsAvailable: true } item)
            {
                args.Cancel = true;
                return;
            }
            var deferral = args.GetDeferral();
            try
            {
                var directory = item.IsArchive ? Path.GetDirectoryName(item.Path)
                    : await backend.ResolveReadableLibraryDirectoryAsync(item.Path);
                if (string.IsNullOrEmpty(directory)) throw new DirectoryNotFoundException();
                Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                args.Cancel = true;
                status.Text = "无法打开所在目录，请确认磁盘已连接。";
                services.GetService<ILogger<ShellPage>>()?.LogWarning(ex, "快速找书打开目录失败");
            }
            finally
            {
                deferral.Complete();
            }
        };
        results.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter || Selected()?.IsAvailable != true) return;
            args.Handled = true;
            openFromList = true;
            dialog.Hide();
        };
        input.TextChanged += async (_, _) => await FindAsync(debounce: true);
        input.KeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Enter && Selected()?.IsAvailable == true)
            {
                args.Handled = true;
                openFromList = true;
                dialog.Hide();
                return;
            }
            if (args.Key is not (VirtualKey.Up or VirtualKey.Down) || results.Items.Count == 0) return;
            args.Handled = true;
            var step = args.Key == VirtualKey.Up ? -1 : 1;
            results.SelectedIndex = Math.Clamp(results.SelectedIndex + step, 0, results.Items.Count - 1);
            results.ScrollIntoView(results.SelectedItem);
        };

        try
        {
            var action = await dialog.ShowAsync();
            if (Selected() is not { } item) return;
            if (goToTasks)
            {
                var downloads = await backend.GetDownloadsAsync();
                var taskId = downloads.Items.FirstOrDefault(task =>
                    string.Equals(JmComicService.ParseMangaId(task.Url).MangaId, item.MangaId, StringComparison.Ordinal))?.Id;
                NavigateToPage("tasks", taskId);
            }
            else if ((action == ContentDialogResult.Primary || openFromList) && item.IsAvailable)
            {
                var destination = item.IsArchive ? new ReaderNavigationArgs(null, null, item.Path)
                    : new ReaderNavigationArgs(item.Path, null);
                ContentFrame.Navigate(typeof(ReaderPage), destination);
            }
        }
        catch (COMException ex) when ((uint)ex.HResult == 0x8000000E)
        {
            // The current page already owns a modal dialog.
        }
        catch (Exception ex)
        {
            services.GetService<ILogger<ShellPage>>()?.LogWarning(ex, "快速找书操作失败");
        }
        finally
        {
            search?.Cancel();
            _quickLibraryDialog = null;
        }

        async Task FindAsync(bool debounce)
        {
            search?.Cancel();
            using var request = new CancellationTokenSource();
            search = request;
            var token = request.Token;
            var keyword = input.Text.Trim();
            results.ItemsSource = null;
            status.Text = "正在查找…";
            try
            {
                if (debounce) await Task.Delay(180, token);
                var cached = await searchService.FindAsync(keyword, token, snapshotOnly: true);
                token.ThrowIfCancellationRequested();
                if (cached.HasSnapshot || cached.Items.Count > 0)
                {
                    ShowRows(cached);
                    status.Text = "正在核对本地书库…";
                }
                var matches = await searchService.FindAsync(keyword, token);
                token.ThrowIfCancellationRequested();
                if (matches.LibraryUnavailable && cached.HasSnapshot)
                {
                    status.Text = "暂时无法核对书库，已保留上次结果。";
                    return;
                }
                ShowRows(matches);
                status.Text = matches.LibraryUnavailable ? "暂时无法读取书库，仍可查找压缩包记录。" :
                    matches.Total == 0 ? "没有找到本地漫画或压缩包记录。" :
                    matches.Total > matches.Items.Count && keyword.Length > 0
                        ? $"显示前 {matches.Items.Count} 项，请继续输入缩小范围。" : string.Empty;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception)
            {
                if (!token.IsCancellationRequested) status.Text = "无法读取书库，请稍后重试。";
            }
            finally
            {
                if (ReferenceEquals(search, request)) search = null;
            }
        }

        void ShowRows(QuickLibraryMatches matches)
        {
            var selectedPath = Selected()?.Path;
            var rows = matches.Items.Select(CreateQuickLibraryRow).ToArray();
            var selectedIndex = Array.FindIndex(rows, row => row.Tag is QuickLibraryMatch item &&
                string.Equals(item.Path, selectedPath, StringComparison.OrdinalIgnoreCase));
            results.ItemsSource = rows;
            results.SelectedIndex = selectedIndex >= 0 ? selectedIndex : rows.Length > 0 ? 0 : -1;
        }
    }

    private static ListViewItem CreateQuickLibraryRow(QuickLibraryMatch item)
    {
        var labels = new StackPanel { Spacing = 2, Margin = new Thickness(0, 4, 0, 4) };
        labels.Children.Add(new TextBlock { Text = item.Title, TextTrimming = TextTrimming.CharacterEllipsis });
        labels.Children.Add(new TextBlock { Text = item.Subtitle, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
        var row = new ListViewItem { Tag = item, Content = labels, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(row, $"{item.Title}，{item.Subtitle}");
        ToolTipService.SetToolTip(row, item.Path);
        return row;
    }
}
