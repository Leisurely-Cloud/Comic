using System;
using System.Threading;
using System.Threading.Tasks;
using Comic.WinUI.Services.Native;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace Comic.WinUI.Views;

public sealed partial class LibraryPage
{
    private LibraryStorageService? _observedLibrary;
    private CancellationTokenSource? _deferredRefresh;

    private void StartObservingDownloads()
    {
        _observedLibrary = ((App)Application.Current).Services.GetRequiredService<LibraryStorageService>();
        _observedLibrary.DownloadLibraryChanged += OnDownloadLibraryChanged;
    }

    private void StopObservingDownloads()
    {
        if (_observedLibrary is not null) _observedLibrary.DownloadLibraryChanged -= OnDownloadLibraryChanged;
        _observedLibrary = null;
        _deferredRefresh?.Cancel();
    }

    private void OnDownloadLibraryChanged(object? sender, EventArgs args)
    {
        DispatcherQueue.TryEnqueue(QueueObservedRefresh);
    }

    private async void QueueObservedRefresh()
    {
        if (!_archivePageActive) return;
        _deferredRefresh?.Cancel();
        using var request = new CancellationTokenSource();
        _deferredRefresh = request;
        var token = request.Token;

        try
        {
            do { await Task.Delay(450, token); } while (!CanAcceptArchiveDrop || ViewModel.IsLoading);
            token.ThrowIfCancellationRequested();
            await ViewModel.RefreshChangedItemsAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_deferredRefresh, request)) _deferredRefresh = null;
        }
    }
}
