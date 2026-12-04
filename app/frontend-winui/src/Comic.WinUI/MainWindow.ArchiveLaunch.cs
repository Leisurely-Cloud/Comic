using Comic.WinUI.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Comic.WinUI;

public sealed partial class MainWindow
{
    private string? _pendingLaunchArchive;
    private DispatcherQueueTimer? _archiveLaunchTimer;
    private bool _archiveLaunchReady;

    internal void HandleRedirectedLaunch(string? archive)
    {
        if (_windowClosed) return;
        ShowMainWindow();
        if (archive is null) return;
        _pendingLaunchArchive = archive;
        OpenPendingLaunchArchive();
    }

    private void OpenPendingLaunchArchive()
    {
        if (_windowClosed || !_archiveLaunchReady || _pendingLaunchArchive is not { } path ||
            MainFrame.Content is not ShellPage shell) return;

        if (_quickSetupOpen || RootGrid.XamlRoot is { } root &&
            VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.IsOpen && popup.Child is not ToolTip))
        {
            if (_archiveLaunchTimer is null)
            {
                _archiveLaunchTimer = DispatcherQueue.CreateTimer();
                _archiveLaunchTimer.Interval = TimeSpan.FromMilliseconds(200);
                _archiveLaunchTimer.Tick += (_, _) => OpenPendingLaunchArchive();
            }
            if (!_archiveLaunchTimer.IsRunning) _archiveLaunchTimer.Start();
            return;
        }

        _archiveLaunchTimer?.Stop();
        _pendingLaunchArchive = null;
        shell.OpenLaunchedArchive(path);
    }
}
