using Microsoft.UI.Xaml;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Comic.WinUI.Views;

public sealed partial class LibraryPage
{
    private bool _exportFolderPickerOpen;

    private async void OnExportMarkedCbzClick(object sender, RoutedEventArgs e)
    {
        if (_exportFolderPickerOpen || ViewModel.IsExporting) return;
        var owner = ViewModel;
        var selected = owner.Items.Where(item => item.IsMarked).Select(item => item.RootDir).ToArray();
        if (selected.Length == 0)
        {
            owner.PageError = "请先勾选当前页中要导出的漫画。";
            return;
        }

        if (((App)Application.Current).MainWindow is not { } window) return;
        string? destination;
        _exportFolderPickerOpen = true;
        try
        {
            using var archiveBlock = BlockArchiveInput();
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                CommitButtonText = "导出整本 CBZ",
            };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            destination = (await picker.PickSingleFolderAsync())?.Path;
        }
        catch (Exception ex)
        {
            owner.PageError = $"选择输出目录失败：{ex.Message}";
            return;
        }
        finally { _exportFolderPickerOpen = false; }

        if (destination is not null && _archivePageActive && ReferenceEquals(ViewModel, owner))
            await owner.ExportMarkedCbzAsync(selected, destination);
    }
}
