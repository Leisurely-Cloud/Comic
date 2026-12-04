using Comic.WinUI.Services;
using Comic.WinUI.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Comic.WinUI;

public sealed partial class MainWindow
{
    private bool _quickSetupOpen;

    internal async Task<bool> ShowQuickSetupAsync(XamlRoot xamlRoot, bool firstRun = false)
    {
        if (_windowClosed || _quickSetupOpen) return false;
        var services = ((App)Application.Current).Services;
        var backend = services.GetRequiredService<BackendClient>();
        var current = await backend.GetSettingsAsync();
        if (_windowClosed || _quickSetupOpen) return false;

        var folder = new TextBox
        {
            Text = current.StorageRoot,
            PlaceholderText = "选择漫画下载目录",
        };
        AutomationProperties.SetName(folder, "漫画下载目录");
        var folderRow = new Grid { ColumnSpacing = 8 };
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        folderRow.Children.Add(folder);
        var browse = new Button { Content = "浏览…" };
        Grid.SetColumn(browse, 1);
        folderRow.Children.Add(browse);

        var concurrent = new ComboBox { Header = "同时下载的漫画任务数" };
        for (var tasks = 1; tasks <= 8; tasks++) concurrent.Items.Add(tasks);
        concurrent.SelectedIndex = _applicationSettings.MaxConcurrentDownloadTasks - 1;
        var notification = new ToggleSwitch
        {
            Header = "下载完成通知",
            IsOn = _applicationSettings.NotifyDownloadBatches,
            OnContent = "开",
            OffContent = "关",
        };
        var error = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        browse.Click += async (_, _) =>
        {
            browse.IsEnabled = false;
            try
            {
                var selected = await PickDownloadFolderAsync();
                if (selected is not null) folder.Text = selected;
            }
            catch (Exception ex)
            {
                error.Message = $"选择目录失败：{ex.Message}";
                error.IsOpen = true;
            }
            finally { browse.IsEnabled = true; }
        };

        var fields = new StackPanel { Spacing = 12 };
        fields.Children.Add(new TextBlock { Text = "漫画下载目录" });
        fields.Children.Add(folderRow);
        fields.Children.Add(concurrent);
        fields.Children.Add(notification);
        fields.Children.Add(error);
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = RootGrid.ActualTheme,
            Title = "快速设置",
            Content = fields,
            PrimaryButtonText = "保存",
            CloseButtonText = firstRun ? "跳过" : "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                backend.ApplyQuickSetup(folder.Text, concurrent.SelectedIndex + 1, notification.IsOn);
                services.GetRequiredService<ShellViewModel>().StorageRoot = _applicationSettings.StorageRoot;
            }
            catch (Exception ex)
            {
                args.Cancel = true;
                error.Message = $"设置未保存：{ex.Message}";
                error.IsOpen = true;
            }
        };
        if (firstRun)
        {
            dialog.Closing += (_, args) =>
            {
                if (_windowClosed || args.Result != ContentDialogResult.None) return;
                try { _applicationSettings.CompleteQuickSetup(); }
                catch (Exception ex)
                {
                    args.Cancel = true;
                    error.Message = $"无法记录跳过状态：{ex.Message}";
                    error.IsOpen = true;
                }
            };
        }

        _quickSetupOpen = true;
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
        finally
        {
            _quickSetupOpen = false;
            if (!firstRun) OpenPendingTrayTasks();
            if (!firstRun && _openBatchImportWhenReady)
            {
                _openBatchImportWhenReady = false;
                OpenBatchImportFromShortcut();
            }
        }
    }

    internal async Task<string?> PickDownloadFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        return (await picker.PickSingleFolderAsync())?.Path;
    }
}
