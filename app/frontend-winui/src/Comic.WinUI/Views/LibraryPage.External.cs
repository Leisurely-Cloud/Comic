using System;
using Comic.WinUI.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Comic.WinUI.Views;

public sealed partial class LibraryPage
{
    private ContentDialog? _externalFoldersDialog;

    private async void OnExternalFoldersClick(object sender, RoutedEventArgs e)
    {
        if (!CanAcceptArchiveDrop || _externalFoldersDialog is not null) return;
        using var archiveBlock = BlockArchiveInput();
        try
        {
            while (_archivePageActive)
            {
                var folders = await ViewModel.GetExternalFoldersAsync();
                if (!_archivePageActive) return;

                var summary = new TextBlock
                {
                    Text = "选择包含多部漫画的上一级目录。挂载后可在书库搜索和阅读，原目录保留在原位置。",
                    TextWrapping = TextWrapping.Wrap,
                };
                var list = new ListBox { MaxHeight = 240 };
                foreach (var folder in folders)
                {
                    var text = new TextBlock
                    {
                        Text = folder.IsAvailable ? folder.Path : $"{folder.Path}（目前不可用）",
                        TextWrapping = TextWrapping.Wrap,
                    };
                    list.Items.Add(new ListBoxItem { Content = text, Tag = folder });
                }

                var panel = new StackPanel { Spacing = 12 };
                panel.Children.Add(summary);
                if (folders.Count == 0) panel.Children.Add(new TextBlock { Text = "还没有挂载目录" });
                else panel.Children.Add(list);

                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "外部书库",
                    Content = panel,
                    PrimaryButtonText = "添加目录",
                    SecondaryButtonText = "解除挂载",
                    CloseButtonText = "关闭",
                    IsSecondaryButtonEnabled = false,
                };
                list.SelectionChanged += (_, _) => dialog.IsSecondaryButtonEnabled = list.SelectedItem is not null;
                _externalFoldersDialog = dialog;
                var result = await dialog.ShowAsync();
                _externalFoldersDialog = null;
                if (!_archivePageActive || result == ContentDialogResult.None) return;

                if (result == ContentDialogResult.Primary)
                {
                    var window = ((App)Application.Current).MainWindow
                        ?? throw new InvalidOperationException("无法获取当前窗口。");
                    var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
                    picker.FileTypeFilter.Add("*");
                    InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
                    var chosen = await picker.PickSingleFolderAsync();
                    if (chosen is not null && _archivePageActive)
                        await ViewModel.MountExternalFolderAsync(chosen.Path);
                }
                else if (list.SelectedItem is ListBoxItem { Tag: ExternalLibraryFolder folder })
                {
                    await ViewModel.UnmountExternalFolderAsync(folder.Path);
                }
            }
        }
        catch (Exception ex)
        {
            if (_archivePageActive) ViewModel.PageError = $"外部书库设置失败：{ex.Message}";
        }
        finally { _externalFoldersDialog = null; }
    }
}
