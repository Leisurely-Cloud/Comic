using System;
using System.IO;
using System.Threading;
using Comic.WinUI.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI.ViewManagement;

namespace Comic.WinUI.Controls;

public sealed class LibraryCoverImage : UserControl
{
    public static readonly DependencyProperty CoverSourceProperty =
        DependencyProperty.Register(nameof(CoverSource), typeof(string), typeof(LibraryCoverImage),
            new PropertyMetadata(string.Empty, OnCoverChanged));

    public static readonly DependencyProperty FallbackSourceProperty =
        DependencyProperty.Register(nameof(FallbackSource), typeof(string), typeof(LibraryCoverImage),
            new PropertyMetadata(string.Empty, OnCoverChanged));

    public static readonly DependencyProperty RevisionProperty =
        DependencyProperty.Register(nameof(Revision), typeof(long), typeof(LibraryCoverImage),
            new PropertyMetadata(0L, OnCoverChanged));

    public static readonly DependencyProperty TintTargetProperty =
        DependencyProperty.Register(nameof(TintTarget), typeof(Border), typeof(LibraryCoverImage),
            new PropertyMetadata(null, OnCoverChanged));

    private readonly Image _image = new() { Stretch = Stretch.UniformToFill };
    private CancellationTokenSource? _load;
    private bool _loaded;
    private bool _refreshScheduled;

    public LibraryCoverImage()
    {
        Content = _image;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        IsTabStop = false;
        Loaded += (_, _) => { _loaded = true; Invalidate(); };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            _load?.Cancel();
            _image.Source = null;
            if (TintTarget is { } target) target.Background = null;
        };
    }

    public string CoverSource { get => (string)GetValue(CoverSourceProperty); set => SetValue(CoverSourceProperty, value); }
    public string FallbackSource { get => (string)GetValue(FallbackSourceProperty); set => SetValue(FallbackSourceProperty, value); }
    public long Revision { get => (long)GetValue(RevisionProperty); set => SetValue(RevisionProperty, value); }
    public Border? TintTarget { get => (Border?)GetValue(TintTargetProperty); set => SetValue(TintTargetProperty, value); }

    private static void OnCoverChanged(DependencyObject target, DependencyPropertyChangedEventArgs args) =>
        ((LibraryCoverImage)target).Invalidate();

    private void Invalidate()
    {
        _load?.Cancel();
        _image.Source = null;
        if (TintTarget is { } target) target.Background = null;
        if (!_loaded || _refreshScheduled) return;
        _refreshScheduled = DispatcherQueue.TryEnqueue(Refresh);
    }

    private async void Refresh()
    {
        _refreshScheduled = false;
        if (!_loaded || (string.IsNullOrWhiteSpace(CoverSource) && string.IsNullOrWhiteSpace(FallbackSource))) return;
        using var request = new CancellationTokenSource();
        _load = request;
        var token = request.Token;
        try
        {
            var service = ((App)Application.Current).Services.GetRequiredService<LibraryCoverCache>();
            var source = CoverSource;
            var fallback = FallbackSource;
            var path = await System.Threading.Tasks.Task.Run(() => service.GetThumbnailAsync(source, fallback, token), token);
            token.ThrowIfCancellationRequested();
            if (path is null) return;

            await using var cache = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var stream = cache.AsRandomAccessStream();
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            token.ThrowIfCancellationRequested();
            _image.Source = bitmap;
            if (TintTarget is { } target && !new AccessibilitySettings().HighContrast)
            {
                var color = await System.Threading.Tasks.Task.Run(() => CoverAccent.ReadAsync(path, token), token);
                if (color is { } tint && !token.IsCancellationRequested && ReferenceEquals(TintTarget, target))
                    target.Background = new SolidColorBrush(tint);
            }
        }
        catch (Exception)
        {
            // An unreadable or obsolete thumbnail leaves the existing placeholder visible.
        }
        finally
        {
            if (ReferenceEquals(_load, request)) _load = null;
        }
    }
}
