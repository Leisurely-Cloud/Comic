using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Comic.WinUI.Models;
using Comic.WinUI.Services;
using Comic.WinUI.Services.Native;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Comic.WinUI.ViewModels;

public partial class ReaderPageViewModel : ObservableObject
{
    private const int StripZoomMinimum = ApplicationSettingsService.StripZoomMinimum;
    private const int StripZoomMaximum = ApplicationSettingsService.StripZoomMaximum;
    private const int PagedZoomMinimum = 50;
    private const int PagedZoomMaximum = 300;

    private readonly BackendClient _backendClient;
    private readonly IDispatcher _dispatcherQueue;
    private readonly ReadingProgressService _readingProgressService;
    private readonly RecentArchiveService _recentArchives;
    private readonly ReaderPreferenceService _readerPreferences;
    private readonly string _defaultReaderMode;
    private readonly int _defaultStripZoom;
    private readonly Func<byte[], CancellationToken, Task<BitmapImage>> _decodePagedImage;
    private readonly Func<byte[], BitmapImage> _decodeStripImage;
    private CancellationTokenSource? _pagedImageCts;
    private int _pagedImageRequest;
    private int _failedPagedImageIndex = -1;
    internal Task PagedImageApplication { get; private set; } = Task.CompletedTask;
    internal Task ImagePreloading { get; private set; } = Task.CompletedTask;

    private CancellationTokenSource? _imageCts;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _preloadCts;
    private byte[]? _nextImageCache;
    private int _nextImageCacheIndex = -1;
    private string _rootDir = string.Empty;
    private string? _archivePath;
    private bool _archiveRecorded;
    private bool _isOnlineMode;
    private List<string> _currentImagePaths = [];
    private List<JmImageSource> _currentImageSources = [];
    private int _pendingImageIndex = -1;
    private bool _pendingChapterEnd;
    private bool _hasRecordedVisiblePage;
    private ChapterImages? _pendingChapterImages;

    private sealed record ChapterImages(List<string> Paths, List<JmImageSource> Sources)
    {
        public int Count => Paths.Count + Sources.Count;
    }

    public ReaderPageViewModel(
        BackendClient backendClient,
        ApplicationSettingsService applicationSettings,
        ReadingProgressService readingProgressService,
        ReaderPreferenceService readerPreferences,
        IDispatcher dispatcher,
        ReadingBookmarkService? bookmarks = null,
        RecentArchiveService? recentArchives = null)
        : this(backendClient, applicationSettings, readingProgressService, readerPreferences, dispatcher, DecodePagedImageAsync, bookmarks, recentArchives)
    {
    }

    internal ReaderPageViewModel(
        BackendClient backendClient,
        ApplicationSettingsService applicationSettings,
        ReadingProgressService readingProgressService,
        ReaderPreferenceService readerPreferences,
        IDispatcher dispatcher,
        Func<byte[], CancellationToken, Task<BitmapImage>> decodePagedImage,
        ReadingBookmarkService? bookmarks = null,
        RecentArchiveService? recentArchives = null,
        Func<byte[], BitmapImage>? decodeStripImage = null)
    {
        _bookmarks = bookmarks ?? new ReadingBookmarkService(applicationSettings);
        _decodePagedImage = decodePagedImage;
        _decodeStripImage = decodeStripImage ?? DecodeStripImage;
        _backendClient = backendClient;
        _dispatcherQueue = dispatcher;
        _readingProgressService = readingProgressService;
        _recentArchives = recentArchives ?? new RecentArchiveService(applicationSettings);
        _readerPreferences = readerPreferences;
        _defaultReaderMode = applicationSettings.DefaultReaderMode;
        _defaultStripZoom = applicationSettings.DefaultStripZoomPercent;
        IsStripMode = applicationSettings.DefaultReaderMode == ApplicationSettingsService.ReaderStrip;
        StripZoomPercent = applicationSettings.DefaultStripZoomPercent;
    }

    public event Action<int>? StripPositionRestoreRequested;

    public ObservableCollection<ReaderChapterDto> Chapters { get; } = [];

    public ObservableCollection<ReaderStripImageItemViewModel> StripImages { get; } = [];

    [ObservableProperty]
    public partial string MangaTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial ReaderChapterDto? SelectedChapter { get; set; }

    [ObservableProperty]
    public partial int CurrentImageIndex { get; set; }

    [ObservableProperty]
    public partial int TotalImages { get; set; }

    [ObservableProperty]
    public partial BitmapImage? CurrentImage { get; set; }

    [ObservableProperty]
    public partial BitmapImage? SecondaryImage { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string PageError { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasFailedPagedImage { get; set; }

    [ObservableProperty]
    public partial bool IsStripMode { get; set; }

    [ObservableProperty]
    public partial bool IsDoublePage { get; set; }

    [ObservableProperty]
    public partial bool IsRightToLeft { get; set; }

    public int ReaderModeIndex
    {
        get => IsStripMode ? 2 : IsDoublePage ? 1 : 0;
        set
        {
            IsStripMode = value == 2;
            IsDoublePage = value == 1;
            OnPropertyChanged();
            SaveReaderPreference();
        }
    }

    public ReaderShortcutPreference Shortcuts => _readerPreferences.Shortcuts;
    public FlowDirection PageFlowDirection => IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    [ObservableProperty]
    public partial int StripZoomPercent { get; set; } = ApplicationSettingsService.DefaultStripZoom;

    [ObservableProperty]
    public partial int PagedZoomPercent { get; set; } = 100;

    public string StripZoomText => $"{StripZoomPercent}%";

    public string PagedZoomText => $"{PagedZoomPercent}%";

    public bool CanZoomStripOut => StripZoomPercent > StripZoomMinimum;

    public bool CanZoomStripIn => StripZoomPercent < StripZoomMaximum;

    public bool CanZoomPagedOut => PagedZoomPercent > PagedZoomMinimum;

    public bool CanZoomPagedIn => PagedZoomPercent < PagedZoomMaximum;

    public bool HasPreviousImage => CurrentImageIndex > 0;

    private int ImageNavigationStep => IsDoublePage && !IsStripMode ? 2 : 1;

    public bool HasNextImage => CurrentImageIndex < TotalImages - ImageNavigationStep;

    public string PageIndicator => TotalImages > 0
        ? IsDoublePage && CurrentImageIndex + 1 < TotalImages
            ? $"{CurrentImageIndex + 1}-{CurrentImageIndex + 2} / {TotalImages}"
            : $"{CurrentImageIndex + 1} / {TotalImages}"
        : "";

    public bool CanToggleReaderMode => true;

    public bool HasChapters => Chapters.Count > 0;

    public bool HasPreviousChapter
    {
        get
        {
            if (SelectedChapter is null) return false;
            return Chapters.IndexOf(SelectedChapter) > 0;
        }
    }

    public bool HasNextChapter
    {
        get
        {
            if (SelectedChapter is null) return false;
            return Chapters.IndexOf(SelectedChapter) < Chapters.Count - 1;
        }
    }

    public string ChapterProgress
    {
        get
        {
            if (SelectedChapter is null || Chapters.Count == 0) return "";
            return $"{Chapters.IndexOf(SelectedChapter) + 1}/{Chapters.Count}";
        }
    }

    public bool HasPreviousImageOrChapter => CanGoPrevious();

    public bool HasNextImageOrChapter => CanGoNext();

    [RelayCommand]
    public Task LoadAsync(string rootDir, CancellationToken cancellationToken = default) =>
        LoadLocalCoreAsync(rootDir, false, cancellationToken);

    [RelayCommand]
    public Task LoadArchiveAsync(string archivePath, CancellationToken cancellationToken = default) =>
        LoadLocalCoreAsync(archivePath, true, cancellationToken);

    private async Task LoadLocalCoreAsync(string rootDir, bool archive, CancellationToken cancellationToken)
    {
        cancellationToken = BeginSession(cancellationToken);
        _rootDir = rootDir;
        _isOnlineMode = false;
        OnPropertyChanged(nameof(CanToggleReaderMode));
        IsLoading = true;
        PageError = string.Empty;

        try
        {
            if (archive) _rootDir = _archivePath = Path.GetFullPath(rootDir);
            ApplyReaderPreference(_rootDir);
            var result = await (archive
                ? _backendClient.OpenArchiveAsync(_rootDir, cancellationToken)
                : _backendClient.GetReaderChaptersAsync(_rootDir, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            MangaTitle = result.MangaTitle;

            Chapters.Clear();
            foreach (var ch in result.Chapters)
            {
                Chapters.Add(ch);
            }
            OnPropertyChanged(nameof(HasChapters));

            if (Chapters.Count > 0)
            {
                var selectedChapter = Chapters[0];
                var progress = _readingProgressService.Get(_rootDir);
                if (progress is not null)
                {
                    foreach (var chapter in Chapters)
                    {
                        if (!string.Equals(
                                chapter.DirName,
                                progress.ChapterDirectoryName,
                                StringComparison.Ordinal))
                        {
                            continue;
                        }

                        selectedChapter = chapter;
                        _pendingImageIndex = progress.PageIndex;
                        break;
                    }
                }

                SelectedChapter = selectedChapter;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (BackendApiException ex)
        {
            if (!cancellationToken.IsCancellationRequested) PageError = ex.Error.Message;
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested) PageError = $"加载章节异常: {ex.Message}";
        }
        finally
        {
            // After selecting a chapter, its image load owns the busy state through decoding.
            if (_sessionCts?.Token == cancellationToken && SelectedChapter is null) IsLoading = false;
        }
    }

    /// <summary>在线模式:按漫画链接加载章节列表,不依赖本地书库。</summary>
    [RelayCommand]
    public async Task LoadOnlineAsync(string mangaUrl, CancellationToken cancellationToken = default)
    {
        cancellationToken = BeginSession(cancellationToken);
        _rootDir = mangaUrl;
        _isOnlineMode = true;
        ApplyReaderPreference(mangaUrl);
        OnPropertyChanged(nameof(CanToggleReaderMode));
        IsLoading = true;
        PageError = string.Empty;

        try
        {
            var detail = await _backendClient.ResolveMangaAsync(
                new MangaResolveRequest
                {
                    Url = mangaUrl,
                    SiteKey = SiteCatalog.Key,
                },
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            MangaTitle = detail.Title;

            Chapters.Clear();
            var order = 0;
            foreach (var chapter in detail.Chapters)
            {
                order++;
                Chapters.Add(new ReaderChapterDto
                {
                    DirName = ExtractChapterId(chapter.Url),
                    Title = chapter.Title,
                    Order = order,
                    ImageCount = 0,
                });
            }
            OnPropertyChanged(nameof(HasChapters));

            if (Chapters.Count > 0)
            {
                var selectedChapter = Chapters[0];
                var progress = _readingProgressService.Get(mangaUrl);
                if (progress is not null)
                {
                    foreach (var chapter in Chapters)
                    {
                        if (!string.Equals(
                                chapter.DirName,
                                progress.ChapterDirectoryName,
                                StringComparison.Ordinal))
                        {
                            continue;
                        }

                        selectedChapter = chapter;
                        _pendingImageIndex = progress.PageIndex;
                        break;
                    }
                }

                SelectedChapter = selectedChapter;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (BackendApiException ex)
        {
            if (!cancellationToken.IsCancellationRequested) PageError = ex.Error.Message;
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested) PageError = $"加载在线章节异常: {ex.Message}";
        }
        finally
        {
            if (_sessionCts?.Token == cancellationToken && SelectedChapter is null) IsLoading = false;
        }
    }

    private static string ExtractChapterId(string url)
    {
        var parsed = JmComicService.ParseMangaId(url);
        return parsed.StartChapterId ?? parsed.MangaId ?? string.Empty;
    }

    partial void OnSelectedChapterChanged(ReaderChapterDto? value)
    {
        OnPropertyChanged(nameof(HasPreviousChapter));
        OnPropertyChanged(nameof(HasNextChapter));
        OnPropertyChanged(nameof(ChapterProgress));
        OnPropertyChanged(nameof(HasPreviousImageOrChapter));
        OnPropertyChanged(nameof(HasNextImageOrChapter));
        if (value is not null)
        {
            var prepared = _pendingChapterImages;
            _pendingChapterImages = null;
            var startAtEnd = _pendingChapterEnd;
            _pendingChapterEnd = false;
            ChapterLoading = LoadChapterImagesAsync(value, _sessionCts?.Token ?? CancellationToken.None, prepared, startAtEnd);
        }
    }

    partial void OnIsStripModeChanged(bool value)
    {
        OnPropertyChanged(nameof(ReaderModeIndex));
        SaveReaderPreference();
        if (CurrentImageCount == 0) return;

        if (value)
        {
            Interlocked.Increment(ref _pagedImageRequest);
            _pagedImageCts?.Cancel();
            HasFailedPagedImage = false;
            PageError = string.Empty;
            IsLoading = false;
            CurrentImage = null;
            SecondaryImage = null;
            RebuildStripImages();
            StripPositionRestoreRequested?.Invoke(CurrentImageIndex);
        }
        else
        {
            ClearStripImages();
            _ = ShowImageAsync(
                Math.Clamp(CurrentImageIndex, 0, CurrentImageCount - 1),
                _imageCts?.Token ?? CancellationToken.None);
        }
    }

    partial void OnIsDoublePageChanged(bool value)
    {
        OnPropertyChanged(nameof(ReaderModeIndex));
        SaveReaderPreference();
        if (!IsStripMode && CurrentImageCount > 0)
            _ = ShowImageAsync(CurrentImageIndex, _imageCts?.Token ?? CancellationToken.None);
    }

    partial void OnIsRightToLeftChanged(bool value)
    {
        OnPropertyChanged(nameof(PageFlowDirection));
        SaveReaderPreference();
    }

    partial void OnStripZoomPercentChanged(int value)
    {
        OnPropertyChanged(nameof(StripZoomText));
        OnPropertyChanged(nameof(CanZoomStripOut));
        OnPropertyChanged(nameof(CanZoomStripIn));
        SaveReaderPreference();
    }

    partial void OnPagedZoomPercentChanged(int value)
    {
        OnPropertyChanged(nameof(PagedZoomText));
        OnPropertyChanged(nameof(CanZoomPagedOut));
        OnPropertyChanged(nameof(CanZoomPagedIn));
        SaveReaderPreference();
    }

    public void ChangeStripZoom(int delta)
    {
        StripZoomPercent = Math.Clamp(
            StripZoomPercent + delta,
            StripZoomMinimum,
            StripZoomMaximum);
    }

    public void ResetStripZoom() => StripZoomPercent = 100;

    /// <summary>分页模式缩放(50%–300%),100% 表示图片适应阅读区。</summary>
    public void ChangePagedZoom(int delta)
    {
        PagedZoomPercent = Math.Clamp(
            PagedZoomPercent + delta,
            PagedZoomMinimum,
            PagedZoomMaximum);
    }

    public void ResetPagedZoom() => PagedZoomPercent = 100;

    private async Task<ChapterImages> ReadChapterImagesAsync(ReaderChapterDto chapter, CancellationToken token)
    {
        if (_isOnlineMode)
        {
            var sources = await _backendClient.GetOnlineChapterImageSourcesAsync(chapter.DirName, token);
            return new([], sources.ToList());
        }
        var result = await _backendClient.GetChapterImagesAsync(_rootDir, chapter.DirName, token);
        return new(result.Images, []);
    }

    private async Task LoadChapterImagesAsync(ReaderChapterDto chapter, CancellationToken cancellationToken = default,
        ChapterImages? prepared = null, bool startAtEnd = false)
    {
        Interlocked.Increment(ref _pagedImageRequest);
        _pagedImageCts?.Cancel();
        _imageCts?.Cancel();
        _imageCts?.Dispose();
        _imageCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _imageCts.Token;
        ClearImageCache();

        IsLoading = true;
        HasFailedPagedImage = false;
        _failedPagedImageIndex = -1;
        PageError = string.Empty;
        _currentImagePaths = [];
        _currentImageSources = [];
        ClearStripImages();
        TotalImages = 0;
        CurrentImageIndex = 0;
        CurrentImage = null;
        SecondaryImage = null;

        try
        {
            var images = prepared ?? await ReadChapterImagesAsync(chapter, token);
            token.ThrowIfCancellationRequested();
            _currentImagePaths = images.Paths;
            _currentImageSources = images.Sources;

            var totalCount = CurrentImageCount;
            chapter.ImageCount = totalCount;
            TotalImages = totalCount;
            OnPropertyChanged(nameof(PageIndicator));

            if (totalCount > 0)
            {
                // Resolve backward chapter navigation from the fresh image list, including online chapters
                // whose catalog count is unknown. Keep the final spread aligned with forward navigation.
                var startIndex = startAtEnd
                    ? (totalCount - 1) / ImageNavigationStep * ImageNavigationStep
                    : _pendingImageIndex >= 0 && _pendingImageIndex < totalCount ? _pendingImageIndex : 0;
                _pendingImageIndex = -1;
                CurrentImageIndex = startIndex;
                if (IsStripMode)
                {
                    RebuildStripImages();
                    NotifyImageNavigationChanged();
                    SaveReadingProgress(startIndex);
                    StripPositionRestoreRequested?.Invoke(startIndex);
                }
                else
                {
                    await ShowImageAsync(startIndex, token);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (BackendApiException ex)
        {
            if (!token.IsCancellationRequested) PageError = ex.Error.Message;
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) PageError = $"加载图片异常: {ex.Message}";
        }
        finally
        {
            if (!token.IsCancellationRequested && (IsStripMode || _pagedImageCts is null)) IsLoading = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    public async Task PreviousImageAsync(CancellationToken cancellationToken = default)
    {
        if (CurrentImageIndex > 0)
        {
            await ShowImageAsync(Math.Max(0, CurrentImageIndex - ImageNavigationStep), cancellationToken);
        }
        else if (SelectedChapter is not null)
        {
            var idx = Chapters.IndexOf(SelectedChapter);
            if (idx > 0)
            {
                _pendingImageIndex = -1;
                _pendingChapterEnd = true;
                SelectedChapter = Chapters[idx - 1];
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    public async Task NextImageAsync(CancellationToken cancellationToken = default)
    {
        if (HasNextImage)
        {
            await ShowImageAsync(CurrentImageIndex + ImageNavigationStep, cancellationToken);
        }
        else if (SelectedChapter is not null)
        {
            var idx = Chapters.IndexOf(SelectedChapter);
            if (idx < Chapters.Count - 1)
            {
                _pendingImageIndex = 0;
                SelectedChapter = Chapters[idx + 1];
            }
        }
    }

    private bool CanGoPrevious()
    {
        if (CurrentImageIndex > 0) return true;
        if (SelectedChapter is not null)
        {
            var idx = Chapters.IndexOf(SelectedChapter);
            return idx > 0;
        }
        return false;
    }

    private bool CanGoNext()
    {
        if (HasNextImage) return true;
        if (SelectedChapter is not null)
        {
            var idx = Chapters.IndexOf(SelectedChapter);
            return idx < Chapters.Count - 1;
        }
        return false;
    }

    [RelayCommand]
    public async Task GoToImageAsync(int index, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (index < 0 || index >= TotalImages) return;
        if (IsStripMode)
        {
            SaveReadingProgress(index);
            NotifyImageNavigationChanged();
            StripPositionRestoreRequested?.Invoke(index);
            return;
        }
        await ShowImageAsync(index, cancellationToken);
    }

    [RelayCommand]
    public void PreviousChapter()
    {
        var idx = Chapters.IndexOf(SelectedChapter!);
        if (idx > 0)
        {
            SelectedChapter = Chapters[idx - 1];
        }
    }

    [RelayCommand]
    public void NextChapter()
    {
        var idx = Chapters.IndexOf(SelectedChapter!);
        if (idx < Chapters.Count - 1)
        {
            SelectedChapter = Chapters[idx + 1];
        }
    }

    private async Task ShowImageAsync(int index, CancellationToken cancellationToken)
    {
        var totalCount = CurrentImageCount;
        if (index < 0 || index >= totalCount) return;

        _pagedImageCts?.Cancel();
        var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _imageCts?.Token ?? CancellationToken.None);
        _pagedImageCts = request;
        var token = request.Token;
        var requestId = Interlocked.Increment(ref _pagedImageRequest);
        var doublePage = IsDoublePage;
        var enqueued = false;
        IsLoading = true;
        PageError = string.Empty;
        HasFailedPagedImage = false;
        try
        {
            token.ThrowIfCancellationRequested();
            // 优先使用预加载缓存,否则实时拉取。
            byte[] bytes;
            if (index == _nextImageCacheIndex && _nextImageCache is not null)
            {
                bytes = _nextImageCache;
                _nextImageCache = null;
                _nextImageCacheIndex = -1;
            }
            else
            {
                bytes = await GetImageBytesAtAsync(index, token);
            }

            token.ThrowIfCancellationRequested();
            var secondaryBytes = doublePage && index + 1 < totalCount
                ? await GetImageBytesAtAsync(index + 1, token)
                : null;
            enqueued = _dispatcherQueue.TryEnqueue(() =>
                PagedImageApplication = ApplyPagedImageAsync(bytes, secondaryBytes, index, requestId, request, token));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            enqueued = _dispatcherQueue.TryEnqueue(() =>
            {
                try { if (IsCurrentPagedRequest(requestId, token)) ReportPagedImageFailure(index, ex); }
                finally { FinishPagedRequest(requestId, request, token); }
            });
        }
        finally
        {
            if (!enqueued) FinishPagedRequest(requestId, request, token);
        }
    }

    private async Task ApplyPagedImageAsync(byte[] bytes, byte[]? secondaryBytes, int index,
        int requestId, CancellationTokenSource request, CancellationToken token)
    {
        try
        {
            if (!IsCurrentPagedRequest(requestId, token)) return;
            // 同时覆盖同步异常和异步解码失败；两页都解码成功后才更新显示与阅读进度。
            var primary = await _decodePagedImage(bytes, token);
            if (!IsCurrentPagedRequest(requestId, token)) return;
            var secondary = secondaryBytes is null ? null : await _decodePagedImage(secondaryBytes, token);
            if (!IsCurrentPagedRequest(requestId, token)) return;
            CurrentImage = primary;
            SecondaryImage = secondary;
            CurrentImageIndex = index;
            NotifyImageNavigationChanged();
            PageError = string.Empty;
            HasFailedPagedImage = false;
            _failedPagedImageIndex = -1;
            IsLoading = false;
            SaveVisibleReadingProgress(index);
            RecordArchiveOpened();
            var next = index + (secondaryBytes is null ? 1 : 2);
            if (next < CurrentImageCount) ImagePreloading = PreloadImageAsync(next);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsCurrentPagedRequest(requestId, token)) ReportPagedImageFailure(index, ex);
        }
        finally { FinishPagedRequest(requestId, request, token); }
    }

    private static async Task<BitmapImage> DecodePagedImageAsync(byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bitmap = new BitmapImage();
        using var stream = new MemoryStream(bytes);
        await bitmap.SetSourceAsync(stream.AsRandomAccessStream()).AsTask(token);
        return bitmap;
    }

    private static BitmapImage DecodeStripImage(byte[] bytes)
    {
        var bitmap = new BitmapImage { DecodePixelWidth = 1200 };
        using var stream = new MemoryStream(bytes);
        bitmap.SetSource(stream.AsRandomAccessStream());
        return bitmap;
    }

    private void RecordArchiveOpened()
    {
        if (_archiveRecorded || _archivePath is null || _sessionCts is null || _sessionCts.IsCancellationRequested) return;
        // A chapter index, thumbnail or preloaded byte array does not mean a page was readable.
        // Best-effort history persistence must not interrupt reading if the settings disk is full.
        _archiveRecorded = true;
        _recentArchives.RecordOpened(_archivePath, MangaTitle);
    }

    private bool IsCurrentPagedRequest(int requestId, CancellationToken token) =>
        requestId == _pagedImageRequest && !token.IsCancellationRequested;

    private void ReportPagedImageFailure(int index, Exception error)
    {
        CurrentImage = null;
        SecondaryImage = null;
        CurrentImageIndex = index;
        NotifyImageNavigationChanged();
        _failedPagedImageIndex = index;
        HasFailedPagedImage = true;
        PageError = $"第 {index + 1} 页加载失败，可重试或翻到下一页：{error.Message}";
    }

    private void FinishPagedRequest(int requestId, CancellationTokenSource request, CancellationToken token)
    {
        if (requestId == _pagedImageRequest) IsLoading = false;
        if (ReferenceEquals(_pagedImageCts, request)) _pagedImageCts = null;
        request.Dispose();
    }

    [RelayCommand]
    public Task RetryPagedImageAsync(CancellationToken cancellationToken = default) =>
        _failedPagedImageIndex < 0 ? Task.CompletedTask : ShowImageAsync(_failedPagedImageIndex, cancellationToken);

    /// <summary>按当前模式(在线/本地)读取指定索引的图片字节。</summary>
    private async Task<byte[]> GetImageBytesAtAsync(int index, CancellationToken cancellationToken)
    {
        if (_isOnlineMode)
        {
            return await _backendClient.GetOnlineImageBytesAsync(_currentImageSources[index], cancellationToken);
        }
        return await _backendClient.GetImageBytesAsync(_currentImagePaths[index], cancellationToken);
    }

    /// <summary>预取指定图片到内存缓存;新的预载会取消上一次,避免快速翻页时的竞态。</summary>
    private async Task PreloadImageAsync(int index)
    {
        _preloadCts?.Cancel();
        var request = CancellationTokenSource.CreateLinkedTokenSource(_imageCts?.Token ?? CancellationToken.None);
        _preloadCts = request;
        var token = request.Token;
        try
        {
            var bytes = await GetImageBytesAtAsync(index, token);
            if (token.IsCancellationRequested || !ReferenceEquals(_preloadCts, request)) return;
            _nextImageCache = bytes;
            _nextImageCacheIndex = index;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (!token.IsCancellationRequested && ReferenceEquals(_preloadCts, request))
            {
                _nextImageCache = null;
                _nextImageCacheIndex = -1;
            }
        }
        finally
        {
            if (ReferenceEquals(_preloadCts, request)) _preloadCts = null;
            request.Dispose();
        }
    }

    private void ClearImageCache()
    {
        _preloadCts?.Cancel();
        _preloadCts = null;
        _nextImageCache = null;
        _nextImageCacheIndex = -1;
    }

    public async Task LoadStripImageAsync(ReaderStripImageItemViewModel item)
    {
        var token = item.BeginLoad(_imageCts?.Token ?? CancellationToken.None);
        if (token is null) return;

        try
        {
            // 条漫元素只保存索引；真正读取时按当前章节模式选择本地文件或在线图片源。
            // 元素离开虚拟化窗口会取消 token，避免继续下载已经看不到的在线图片。
            var bytes = await GetImageBytesAtAsync(item.Index, token.Value);
            _dispatcherQueue.TryEnqueue(() =>
            {
                if (!item.CanComplete(token.Value)) return;
                try
                {
                    var bitmap = _decodeStripImage(bytes);
                    if (!item.CanComplete(token.Value)) return;
                    item.Complete(token.Value, bitmap);
                    if (!token.Value.IsCancellationRequested)
                    {
                        if (!_hasRecordedVisiblePage) SaveVisibleReadingProgress();
                        RecordArchiveOpened();
                    }
                }
                catch (Exception ex)
                {
                    item.Fail(token.Value, ex.Message);
                }
            });
        }
        catch (OperationCanceledException)
        {
            item.CancelLoad(token.Value);
        }
        catch (Exception ex)
        {
            _dispatcherQueue.TryEnqueue(() => item.Fail(token.Value, ex.Message));
        }
    }

    public void UnloadStripImage(ReaderStripImageItemViewModel item) => item.Unload();

    private CancellationToken BeginSession(CancellationToken parent)
    {
        Deactivate();
        _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(parent);
        return _sessionCts.Token;
    }

    [RelayCommand]
    public void CancelLoading()
    {
        if (!IsLoading) return;
        Deactivate();
        PageError = "已取消加载，可返回后重新打开漫画。";
    }

    /// <summary>Leave the reader: stop network reads and prevent queued callbacks from restoring images.</summary>
    public void Deactivate()
    {
        Interlocked.Increment(ref _pagedImageRequest);
        _pagedImageCts?.Cancel();
        _imageCts?.Cancel();
        _imageCts?.Dispose();
        _imageCts = null;
        _sessionCts?.Cancel();
        _sessionCts?.Dispose();
        _sessionCts = null;
        var archivePath = _archivePath;
        _archivePath = null;
        _archiveRecorded = false;
        if (archivePath is not null) _backendClient.CloseArchive(archivePath);
        ClearImageCache();
        ClearStripImages();
        _currentImagePaths.Clear();
        _currentImageSources.Clear();
        CurrentImage = null;
        SecondaryImage = null;
        TotalImages = 0;
        IsLoading = false;
        _pendingImageIndex = -1;
        _pendingChapterEnd = false;
        _hasRecordedVisiblePage = false;
        _pendingChapterImages = null;
        _failedPagedImageIndex = -1;
        HasFailedPagedImage = false;
        PageError = string.Empty;
        CurrentImageIndex = 0;
        SelectedChapter = null;
        Chapters.Clear();
        OnPropertyChanged(nameof(HasChapters));
        NotifyImageNavigationChanged();
    }

    private void SaveVisibleReadingProgress(int? pageIndex = null)
    {
        SaveReadingProgress(pageIndex, refreshLastReadAt: !_hasRecordedVisiblePage);
        _hasRecordedVisiblePage = true;
    }

    public void SaveReadingProgress(int? pageIndex = null) => SaveReadingProgress(pageIndex, refreshLastReadAt: false);

    private void SaveReadingProgress(int? pageIndex, bool refreshLastReadAt)
    {
        if (!IsStripMode && (HasFailedPagedImage || IsLoading)) return;
        if (SelectedChapter is null ||
            string.IsNullOrWhiteSpace(_rootDir) ||
            TotalImages <= 0)
        {
            return;
        }

        var normalizedIndex = Math.Clamp(pageIndex ?? CurrentImageIndex, 0, TotalImages - 1);
        if (CurrentImageIndex != normalizedIndex)
        {
            CurrentImageIndex = normalizedIndex;
            NotifyImageNavigationChanged();
        }

        _readingProgressService.Save(_rootDir, SelectedChapter.DirName, normalizedIndex, refreshLastReadAt);
    }

    private void RebuildStripImages()
    {
        ClearStripImages();
        for (var index = 0; index < CurrentImageCount; index++)
        {
            var sourceHint = _isOnlineMode
                ? _currentImageSources[index].Url
                : _currentImagePaths[index];
            StripImages.Add(new ReaderStripImageItemViewModel(index, sourceHint));
        }
    }

    private int CurrentImageCount =>
        _isOnlineMode ? _currentImageSources.Count : _currentImagePaths.Count;

    private void ClearStripImages()
    {
        foreach (var item in StripImages)
        {
            item.Unload();
        }
        StripImages.Clear();
    }

    private void NotifyImageNavigationChanged()
    {
        OnPropertyChanged(nameof(PageIndicator));
        OnPropertyChanged(nameof(HasPreviousImage));
        OnPropertyChanged(nameof(HasNextImage));
        OnPropertyChanged(nameof(HasPreviousImageOrChapter));
        OnPropertyChanged(nameof(HasNextImageOrChapter));
        PreviousImageCommand.NotifyCanExecuteChanged();
        NextImageCommand.NotifyCanExecuteChanged();
    }

    private void ApplyReaderPreference(string mangaKey)
    {
        var preference = _readerPreferences.Get(mangaKey, _defaultReaderMode, _defaultStripZoom);
        IsStripMode = preference.Mode == "strip";
        IsDoublePage = preference.Mode == "spread";
        IsRightToLeft = preference.RightToLeft;
        StripZoomPercent = Math.Clamp(preference.StripZoomPercent, StripZoomMinimum, StripZoomMaximum);
        PagedZoomPercent = Math.Clamp(preference.PagedZoomPercent, PagedZoomMinimum, PagedZoomMaximum);
    }

    private void SaveReaderPreference()
    {
        if (string.IsNullOrWhiteSpace(_rootDir)) return;
        var mode = IsStripMode ? "strip" : IsDoublePage ? "spread" : "paged";
        _readerPreferences.Save(_rootDir, new ReaderPreference(mode, IsRightToLeft, StripZoomPercent, PagedZoomPercent));
    }

    public void SaveShortcuts(ReaderShortcutPreference shortcuts)
    {
        _readerPreferences.SaveShortcuts(shortcuts);
        OnPropertyChanged(nameof(Shortcuts));
    }
}

public partial class ReaderStripImageItemViewModel : ObservableObject
{
    private CancellationTokenSource? _loadCts;

    public ReaderStripImageItemViewModel(int index, string path)
    {
        Index = index;
        Path = path;
    }

    public int Index { get; }

    public string Path { get; }

    public string PageLabel => $"第 {Index + 1} 页";

    [ObservableProperty]
    public partial BitmapImage? Image { get; set; }

    public double DisplayMinimumHeight => ReaderLayoutCalculator.StripItemMinHeight(Image is not null);

    partial void OnImageChanged(BitmapImage? value) => OnPropertyChanged(nameof(DisplayMinimumHeight));

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string Error { get; set; } = string.Empty;

    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    internal CancellationToken? BeginLoad(CancellationToken chapterToken, CancellationToken dialogToken = default)
    {
        if (Image is not null || IsLoading) return null;

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = CancellationTokenSource.CreateLinkedTokenSource(chapterToken, dialogToken);
        IsLoading = true;
        Error = string.Empty;
        OnPropertyChanged(nameof(HasError));
        return _loadCts.Token;
    }

    internal bool CanComplete(CancellationToken token) =>
        _loadCts is not null && _loadCts.Token == token && !token.IsCancellationRequested;

    internal void Complete(CancellationToken token, BitmapImage bitmap)
    {
        if (!CanComplete(token)) return;
        Image = bitmap;
        IsLoading = false;
        ReleaseLoadSource();
    }

    internal void Fail(CancellationToken token, string error)
    {
        if (!CanComplete(token)) return;
        Error = $"第 {Index + 1} 页加载失败：{error}";
        IsLoading = false;
        OnPropertyChanged(nameof(HasError));
        ReleaseLoadSource();
    }

    internal void Unload()
    {
        _loadCts?.Cancel();
        ReleaseLoadSource();
        Image = null;
        IsLoading = false;
    }

    internal void CancelLoad(CancellationToken token)
    {
        if (_loadCts?.Token == token) Unload();
    }

    private void ReleaseLoadSource()
    {
        _loadCts?.Dispose();
        _loadCts = null;
    }
}

/// <summary>阅读器导航参数:本地书库目录、在线漫画链接与明确选择的归档文件三选一。</summary>
public sealed record ReaderNavigationArgs(string? LocalRootDir, string? OnlineMangaUrl, string? ArchivePath = null);
