using System.Runtime.InteropServices;
using Comic.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Comic.WinUI.Views;

public sealed partial class DownloadPage
{
    private ContentDialog? _batchImportDialog;

    private async void OnBatchImportClick(object sender, RoutedEventArgs e) => await ShowBatchImportAsync();

    internal async Task ShowBatchImportAsync()
    {
        if (_batchImportDialog is not null || XamlRoot is null) return;
        var viewModel = ViewModel.BatchImport;
        var panel = new BatchImportPanel(viewModel);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "批量导入漫画",
            Content = panel,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 720d;
        _batchImportDialog = dialog;
        panel.OpenTasksRequested += (_, _) =>
        {
            viewModel.CancelOperation();
            dialog.Hide();
            SetWorkspace(showTasks: true);
        };
        dialog.Opened += (_, _) => panel.FocusInput();
        dialog.Closing += (_, _) => viewModel.CancelOperation();
        try
        {
            await dialog.ShowAsync();
        }
        catch (COMException ex) when ((uint)ex.HResult == 0x8000000E)
        {
            // The active workspace already owns a modal dialog.
        }
        finally
        {
            viewModel.CancelOperation();
            _batchImportDialog = null;
        }
    }
}
