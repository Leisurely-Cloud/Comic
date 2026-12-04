using Comic.WinUI.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace Comic.WinUI.Views;

public sealed partial class ReaderPage
{
    private OverlappedPresenter? _windowedPresenter;
    private OverlappedPresenter? _compactPresenter;
    private RectInt32 _windowedBounds;
    private bool _wasWindowMaximized;
    private bool _stripWindowChangePending;
    private int _stripWindowChangeVersion;

    private MainWindow? ReaderWindow => ((App)Application.Current).MainWindow as MainWindow;
    private bool IsFullscreen => ReaderWindow?.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
    private bool IsCompactReader => _compactPresenter is not null;

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        var window = ReaderWindow;
        if (window is null) return;
        if (IsFullscreen)
        {
            RestoreWindowedMode();
            return;
        }

        var wasCompact = IsCompactReader;
        if (!wasCompact && !RememberWindowedMode(window.AppWindow)) return;

        var stripPage = BeginStripWindowChange();
        window.AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        if (wasCompact)
        {
            _compactPresenter = null;
            ApplyCompactReaderLayout(window, compact: false);
        }
        QueueStripWindowRestore(stripPage);
        Focus(FocusState.Programmatic);
    }

    private void OnCompactReaderClick(object sender, RoutedEventArgs e) => ToggleCompactReader();

    private void ToggleCompactReader()
    {
        var window = ReaderWindow;
        if (window is null) return;
        if (IsCompactReader)
        {
            RestoreWindowedMode();
            return;
        }

        var appWindow = window.AppWindow;
        var display = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Nearest);
        if (display is null || XamlRoot is null) return;
        if (!IsFullscreen && !RememberWindowedMode(appWindow)) return;

        var stripPage = BeginStripWindowChange();
        var presenter = OverlappedPresenter.Create();
        presenter.IsAlwaysOnTop = true;
        presenter.IsMaximizable = false;
        var bounds = GetCompactReaderBounds(display.WorkArea, XamlRoot.RasterizationScale);
        appWindow.SetPresenter(presenter);
        presenter.Restore();
        appWindow.MoveAndResize(bounds, display);
        _compactPresenter = presenter;
        CompactReaderPin.IsChecked = true;
        ApplyCompactReaderLayout(window, compact: true);
        QueueStripWindowRestore(stripPage);
        Focus(FocusState.Programmatic);
    }

    internal static RectInt32 GetCompactReaderBounds(RectInt32 workArea, double scale)
    {
        var margin = (int)Math.Round(16 * scale);
        var width = Math.Max(1, Math.Min((int)Math.Round(440 * scale), workArea.Width - 2 * margin));
        var height = Math.Max(1, Math.Min((int)Math.Round(660 * scale), workArea.Height - 2 * margin));
        return new RectInt32(workArea.X + Math.Max(0, workArea.Width - margin - width),
            workArea.Y + Math.Min(margin, Math.Max(0, workArea.Height - height)), width, height);
    }

    private bool RememberWindowedMode(AppWindow window)
    {
        if (window.Presenter is not OverlappedPresenter presenter) return false;
        _windowedPresenter = presenter;
        _wasWindowMaximized = presenter.State == OverlappedPresenterState.Maximized;
        _windowedBounds = new(window.Position.X, window.Position.Y, window.Size.Width, window.Size.Height);
        return true;
    }

    private void RestoreWindowedMode(bool restoreStrip = true)
    {
        var window = ReaderWindow;
        if (window is null || _windowedPresenter is not { } presenter) return;

        var stripPage = restoreStrip ? BeginStripWindowChange() : null;
        var wasCompact = IsCompactReader;
        window.AppWindow.SetPresenter(presenter);
        if (_wasWindowMaximized) presenter.Maximize();
        else
        {
            presenter.Restore();
            window.AppWindow.MoveAndResize(_windowedBounds);
        }

        _windowedPresenter = null;
        _compactPresenter = null;
        if (wasCompact) ApplyCompactReaderLayout(window, compact: false);
        if (restoreStrip)
        {
            QueueStripWindowRestore(stripPage);
            Focus(FocusState.Programmatic);
        }
    }

    private void ApplyCompactReaderLayout(MainWindow window, bool compact)
    {
        var normal = compact ? Visibility.Collapsed : Visibility.Visible;
        NormalReaderHeader.Visibility = normal;
        NormalChapterBar.Visibility = normal;
        NormalReaderFooter.Visibility = normal;
        NormalPreviousArrow.Visibility = normal;
        NormalNextArrow.Visibility = normal;
        CompactReaderHeader.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        CompactReaderFooter.Visibility = CompactReaderHeader.Visibility;
        window.SetReaderNavigationHidden(compact);
    }

    private (ReaderChapterDto? Chapter, int Page)? BeginStripWindowChange()
    {
        if (ViewModel?.IsStripMode != true) return null;
        if (!_stripWindowChangePending) SaveCurrentStripPosition();
        _stripWindowChangePending = true;
        return (ViewModel.SelectedChapter, ViewModel.CurrentImageIndex);
    }

    private void QueueStripWindowRestore((ReaderChapterDto? Chapter, int Page)? position)
    {
        if (position is not { } saved) return;
        var version = ++_stripWindowChangeVersion;
        _stripWindowChangePending = true;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (version != _stripWindowChangeVersion) return;
            try
            {
                if (IsLoaded && ReferenceEquals(Frame?.Content, this) && ViewModel.SelectedChapter == saved.Chapter)
                    BringStripPageIntoView(saved.Page);
            }
            finally
            {
                if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    if (version == _stripWindowChangeVersion) _stripWindowChangePending = false;
                }))
                    _stripWindowChangePending = false;
            }
        }))
            _stripWindowChangePending = false;
    }

    private void OnCompactReaderPinClick(object sender, RoutedEventArgs e)
    {
        if (_compactPresenter is { } presenter) presenter.IsAlwaysOnTop = CompactReaderPin.IsChecked == true;
    }

    private async void OnCompactPreviousClick(object sender, RoutedEventArgs e) => await TurnCompactPageAsync(previous: true);
    private async void OnCompactNextClick(object sender, RoutedEventArgs e) => await TurnCompactPageAsync(previous: false);

    private async Task TurnCompactPageAsync(bool previous)
    {
        if (!ViewModel.IsStripMode)
        {
            var command = previous ? ViewModel.PreviousImageCommand : ViewModel.NextImageCommand;
            if (command.CanExecute(null)) await command.ExecuteAsync(null);
            return;
        }

        var index = ViewModel.CurrentImageIndex + (previous ? -1 : 1);
        if (index >= 0 && index < ViewModel.TotalImages)
            await ViewModel.GoToImageCommand.ExecuteAsync(index);
        else if (previous)
            await ViewModel.PreviousImageCommand.ExecuteAsync(null);
        else
            await ViewModel.NextImageCommand.ExecuteAsync(null);
    }
}
