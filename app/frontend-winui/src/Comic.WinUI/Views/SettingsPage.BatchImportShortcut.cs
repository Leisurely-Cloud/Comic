using Comic.WinUI.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Comic.WinUI.Views;

public sealed partial class SettingsPage
{
    private async void OnBatchImportShortcutClick(object sender, RoutedEventArgs e)
    {
        if (((App)Application.Current).MainWindow is not MainWindow window) return;
        var settings = ((App)Application.Current).Services.GetRequiredService<ApplicationSettingsService>();
        var input = new TextBox
        {
            Header = "组合键",
            PlaceholderText = BatchImportShortcut.Suggested,
            Text = settings.BatchImportHotKey.Length > 0 ? settings.BatchImportHotKey : BatchImportShortcut.Suggested,
            MaxLength = 26,
        };
        var hint = new TextBlock
        {
            Text = "输入 Ctrl、Alt 或 Shift 与字母、数字、F1–F12 的组合。至少包含 Ctrl 或 Alt。",
            TextWrapping = TextWrapping.Wrap,
        };
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(input);
        content.Children.Add(hint);
        content.Children.Add(feedback);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = "批量导入快捷键",
            Content = content,
            PrimaryButtonText = "保存",
            SecondaryButtonText = "清除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (!BatchImportShortcut.TryParse(input.Text, out var shortcut))
            {
                args.Cancel = true;
                feedback.Text = $"请输入有效组合，例如 {BatchImportShortcut.Suggested}。";
            }
            else if (!window.TrySetBatchImportShortcut(shortcut, out var error))
            {
                args.Cancel = true;
                feedback.Text = error;
            }
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            if (window.TrySetBatchImportShortcut(null, out var error)) return;
            args.Cancel = true;
            feedback.Text = error;
        };
        try { await dialog.ShowAsync(); }
        catch (Exception ex) { ViewModel.SettingsError = $"无法打开快捷键设置：{ex.Message}"; }
        RefreshBatchShortcutStatus();
    }

    private void RefreshBatchShortcutStatus()
    {
        if (((App)Application.Current).MainWindow is MainWindow window)
            BatchImportShortcutStatus.Text = window.BatchImportShortcutStatus;
    }
}
