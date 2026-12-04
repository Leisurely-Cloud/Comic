using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Comic.WinUI.Models;
using Comic.WinUI.Services;
using Comic.WinUI.Services.Native;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Comic.WinUI.ViewModels;

public partial class DownloadPageViewModel : ObservableObject, IDisposable
{
    private readonly BackendClient _backendClient;
    private readonly DownloadEventStream _eventStream;
    private readonly ShellViewModel _shellViewModel;
    private readonly SearchHistoryService _searchHistoryService;
    private readonly ApplicationSettingsService _applicationSettings;
    private readonly ILogger<DownloadPageViewModel> _logger;
    private readonly IDispatcher _dispatcherQueue;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = SnakeCaseNamingPolicy.Instance,
    };

    private CancellationTokenSource? _subscriptionCts;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _resolveCts;
    private CancellationTokenSource? _commentsCts;
    private int _lastEventId;
    private int _searchPage;
    private int _lastSearchPageSize;
    private readonly HashSet<string> _removedTaskIds = new(StringComparer.Ordinal);

    public const int CommentPageSize = 10;

    public DownloadPageViewModel(
        BackendClient backendClient,
        DownloadEventStream eventStream,
        ShellViewModel shellViewModel,
        SearchHistoryService searchHistoryService,
        ApplicationSettingsService applicationSettings,
        ILogger<DownloadPageViewModel> logger,
        IDispatcher dispatcher)
    {
        _backendClient = backendClient;
        _eventStream = eventStream;
        _shellViewModel = shellViewModel;
        _searchHistoryService = searchHistoryService;
        _applicationSettings = applicationSettings;
        _logger = logger;
        _dispatcherQueue = dispatcher;
        Tasks.CollectionChanged += (_, _) => RefreshVisibleTasks();
        HistoryItems.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasHistoryItems));
        Comments.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasComments));
            OnPropertyChanged(nameof(ShowCommentsList));
            OnPropertyChanged(nameof(ShowCommentsEmptyState));
        };
        LoadSearchHistory();
    }

    /// <summary>
    /// 页面导航离开时调用:取消 150ms 状态轮询与在途的搜索/解析请求。
    /// 这个 ViewModel 是 transient,每次导航都会新建一个;不取消的话,被丢弃的实例
    /// 会连同它的轮询循环继续存活,反复切换页面就会叠加多个独立轮询器。
    /// </summary>
    public void Dispose()
    {
        _downloadPageDisposed = true;
        RetryVisibleFailedTasksCommand.Cancel();
        _batchImport?.Dispose();
        CancelAndDispose(ref _subscriptionCts);
        CancelAndDispose(ref _searchCts);
        CancelAndDispose(ref _resolveCts);
        CancelAndDispose(ref _commentsCts);
    }

    private static void CancelAndDispose(ref CancellationTokenSource? source)
    {
        var current = source;
        source = null;
        if (current is null) return;
        try
        {
            current.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放,无需再取消。
        }

        current.Dispose();
    }

    public ObservableCollection<DownloadTaskItemViewModel> Tasks { get; } = [];

    public ObservableCollection<SearchResultItemViewModel> SearchResults { get; } = [];

    public ObservableCollection<ChapterItemViewModel> AvailableChapters { get; } = [];

    public ObservableCollection<DownloadHistoryItem> HistoryItems { get; } = [];

    public ObservableCollection<SearchHistoryEntry> SearchHistory { get; } = [];

    public ObservableCollection<MangaCommentDto> Comments { get; } = [];

    public bool HasSearchHistory => SearchHistory.Count > 0;

    [ObservableProperty]
    public partial bool IsBatchMode { get; set; }

    [ObservableProperty]
    public partial int HistoryPage { get; set; } = 1;

    [ObservableProperty]
    public partial int HistoryTotal { get; set; }

    public bool HasNextHistoryPage => HistoryPage * 20 < HistoryTotal;

    public bool HasHistoryItems => HistoryItems.Count > 0;

    public string HistorySummary => HistoryTotal > 0
        ? $"共 {HistoryTotal} 条记录 · 第 {HistoryPage} 页"
        : "暂无下载历史";

    public int SelectedHistoryCount => HistoryItems.Count(item => item.IsSelected);

    public bool HasSelectedHistory => SelectedHistoryCount > 0;

    public string SelectedHistorySummary => HasSelectedHistory
        ? $"已选择 {SelectedHistoryCount} 条"
        : "未选择记录";

    partial void OnHistoryPageChanged(int value)
    {
        OnPropertyChanged(nameof(HasNextHistoryPage));
        OnPropertyChanged(nameof(HistorySummary));
    }

    partial void OnHistoryTotalChanged(int value)
    {
        OnPropertyChanged(nameof(HasNextHistoryPage));
        OnPropertyChanged(nameof(HistorySummary));
    }

    [ObservableProperty]
    public partial MangaResolveResponse? CurrentManga { get; set; }

    [ObservableProperty]
    public partial DownloadTaskItemViewModel? CurrentTask { get; set; }

    [ObservableProperty]
    public partial string CurrentTaskId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SearchKeyword { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsSearching { get; set; }

    [ObservableProperty]
    public partial bool IsResolving { get; set; }

    [ObservableProperty]
    public partial bool IsUpdatingJmFavorite { get; set; }

    [ObservableProperty]
    public partial string PageError { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDownloadNotice))]
    public partial string DownloadNotice { get; set; } = string.Empty;

    public bool HasDownloadNotice => !string.IsNullOrWhiteSpace(DownloadNotice);

    [ObservableProperty]
    public partial SearchResultItemViewModel? SelectedSearchResult { get; set; }

    [ObservableProperty]
    public partial bool HasSearchResults { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSearchResultsSection))]
    public partial bool IsDirectMangaSelection { get; set; }

    public bool ShowSearchResultsSection => !IsDirectMangaSelection;

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    public partial string SearchStatusText { get; set; } = string.Empty;

    public bool CanLoadMoreSearchResults => HasSearchResults && !IsSearching && !IsLoadingMore && _lastSearchPageSize > 0;

    public string TaskCountSummary => Tasks.Count == 0 ? "暂无任务" : $"共 {Tasks.Count} 个任务";

    public bool HasCurrentTask => CurrentTask is not null;

    public bool HasManga => CurrentManga is not null;

    [ObservableProperty]
    public partial bool IsLoadingComments { get; set; }

    [ObservableProperty]
    public partial string CommentsError { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int CommentTotal { get; set; }

    [ObservableProperty]
    public partial int CommentPage { get; set; } = 1;

    public bool HasComments => Comments.Count > 0;

    public bool HasCommentsError => !string.IsNullOrWhiteSpace(CommentsError);

    public bool ShowCommentsList => HasComments && !IsLoadingComments && !HasCommentsError;

    public bool ShowCommentsEmptyState => HasManga && !IsLoadingComments && !HasCommentsError && !HasComments;

    public bool CanGoPreviousComments => HasManga && !IsLoadingComments && CommentPage > 1;

    public bool CanGoNextComments => HasManga && !IsLoadingComments && CommentPage * CommentPageSize < CommentTotal;

    public string CommentSummary => CommentTotal > 0 ? $"{CommentTotal} 条" : "暂无评论";

    public string CommentPageSummary
    {
        get
        {
            var pageCount = CommentTotal > 0
                ? Math.Max((int)Math.Ceiling(CommentTotal / (double)CommentPageSize), 1)
                : 1;
            return $"第 {CommentPage} / {pageCount} 页";
        }
    }

    public string CurrentMangaTitle => CurrentManga?.Title ?? string.Empty;
    public string CurrentMangaSiteName => CurrentManga?.SiteName ?? string.Empty;
    public string CurrentMangaLatestChapter => CurrentManga?.LatestChapter ?? string.Empty;
    public string CurrentMangaCoverUrl => CurrentManga?.CoverUrl ?? string.Empty;
    public string CurrentMangaDetailHint => CurrentManga?.DetailHint ?? string.Empty;
    public string CurrentMangaIdentityText => CurrentManga is null
        ? string.Empty
        : $"JM {CurrentManga.MangaId} · {CurrentManga.SiteName}";
    public string CurrentMangaAuthorText => string.IsNullOrWhiteSpace(CurrentManga?.Author)
        ? string.Empty
        : $"作者：{CurrentManga.Author}";
    public string CurrentMangaAddedAtText => string.IsNullOrWhiteSpace(CurrentManga?.AddedAt)
        ? string.Empty
        : $"发布：{CurrentManga.AddedAt}";
    public string CurrentMangaTagsText => CurrentManga?.Tags is { Count: > 0 } tags
        ? "标签：" + string.Join(" · ", tags.Take(10))
        : string.Empty;
    public string CurrentMangaDescription => CurrentManga?.Description ?? string.Empty;
    public string JmFavoriteButtonText => CurrentManga?.IsFavorite == true ? "取消收藏" : "收藏";
    public string JmFavoriteButtonGlyph => CurrentManga?.IsFavorite == true ? "\uE735" : "\uE734";
    public bool CanToggleJmFavorite => HasManga && !IsUpdatingJmFavorite;

    public async Task<IReadOnlyList<JmFavoriteFolder>> GetJmFavoriteFolderTargetsAsync(
        CancellationToken cancellationToken = default)
    {
        if (!await EnsureJmLoginAsync(cancellationToken)) return [];
        try
        {
            var response = await _backendClient.GetJmFavoritesAsync(1, cancellationToken: cancellationToken);
            return [new JmFavoriteFolder { Id = "0", Name = "默认收藏夹" },
                    .. response.Folders.Where(folder => folder.Id != "0")];
        }
        catch (Exception ex)
        {
            PageError = $"获取收藏夹失败: {ex.Message}";
            return [];
        }
    }

    public async Task AddCurrentMangaToFavoriteAsync(
        JmFavoriteFolder targetFolder,
        CancellationToken cancellationToken = default)
    {
        var manga = CurrentManga;
        if (manga is null || manga.IsFavorite || !await EnsureJmLoginAsync(cancellationToken)) return;
        IsUpdatingJmFavorite = true;
        OnPropertyChanged(nameof(CanToggleJmFavorite));
        PageError = string.Empty;
        DownloadNotice = string.Empty;
        var added = false;
        try
        {
            await _backendClient.SetJmFavoriteAsync(manga.MangaId, true, cancellationToken);
            added = true;
            manga.IsFavorite = true;
            NotifyJmFavoriteStateChanged();
            if (!string.IsNullOrWhiteSpace(targetFolder.Id) && targetFolder.Id != "0")
            {
                await _backendClient.ManageJmFavoriteFolderAsync(
                    JmFavoriteFolderOperation.Move,
                    folderId: targetFolder.Id,
                    albumId: manga.MangaId,
                    cancellationToken: cancellationToken);
            }
            DownloadNotice = $"已收藏到“{targetFolder.DisplayName}”";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            PageError = added
                ? $"已收藏到默认收藏夹，但移动到“{targetFolder.DisplayName}”失败: {ex.Message}"
                : $"更新收藏失败: {ex.Message}";
        }
        finally
        {
            IsUpdatingJmFavorite = false;
            OnPropertyChanged(nameof(CanToggleJmFavorite));
        }
    }
    public bool HasMangaDetails => !string.IsNullOrWhiteSpace(CurrentMangaTagsText)
        || !string.IsNullOrWhiteSpace(CurrentMangaDescription);
    public string CurrentMangaStatsText
    {
        get
        {
            if (CurrentManga is null) return string.Empty;
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(CurrentManga.TotalViews))
                parts.Add($"浏览 {FormatMetric(CurrentManga.TotalViews)}");
            if (!string.IsNullOrWhiteSpace(CurrentManga.Likes))
                parts.Add($"点赞 {FormatMetric(CurrentManga.Likes)}");
            if (!string.IsNullOrWhiteSpace(CurrentManga.CommentCount))
                parts.Add($"评论 {FormatMetric(CurrentManga.CommentCount)}");
            parts.Add($"章节 {CurrentManga.Chapters.Count}");
            return string.Join("  ·  ", parts);
        }
    }

    private static string FormatMetric(string value) =>
        long.TryParse(value, out var number) ? number.ToString("N0") : value;

    public bool HasChapters => AvailableChapters.Count > 0;

    public bool ShowChapterSelection => HasChapters && !IsResolving;

    /// <summary>
    /// 选章面板的空状态是否可见。必须同时排除“解析中”:解析进行中 CurrentManga 还是 null,
    /// 若只看 HasManga,空状态就会和「正在获取漫画详情和章节」遮罩层同时显示、文字互相重叠
    /// (遮罩层用的 CardBackgroundFillColorDefaultBrush 是半透明卡片色,挡不住下面的内容)。
    /// </summary>
    public bool ShowEmptyState => !HasManga && !IsResolving;

    /// <summary>
    /// 漫画详情/选章内容是否可见。同样要排除“解析中”:切换到另一部漫画时 CurrentManga
    /// 仍是上一部(非 null),不排除就会让旧内容和遮罩层文字重叠。
    /// 加上 <see cref="ShowEmptyState"/> 与 IsResolving,三层任意时刻恰好只有一层可见。
    /// </summary>
    public bool ShowMangaContent => HasManga && !IsResolving;

    public int SelectedChapterCount => AvailableChapters.Count(c => c.IsSelected);

    public string ChapterSelectionSummary => HasChapters
        ? $"已选 {SelectedChapterCount} / {AvailableChapters.Count} 章"
        : "暂无章节";

    public bool CanStartDownload =>
        HasManga && HasChapters && SelectedChapterCount > 0 && !IsBusy && !IsResolving;

    public string DownloadButtonText => SelectedChapterCount > 0
        ? $"下载所选 {SelectedChapterCount} 章"
        : "请先选择章节";

    [RelayCommand]
    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        DownloadNotice = string.Empty;
        return RefreshTasksAsync(cancellationToken);
    }

    [RelayCommand]
    public async Task RefreshTasksAsync(CancellationToken cancellationToken = default)
    {
        IsBusy = true;
        PageError = string.Empty;
        try
        {
            await LoadTaskListAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // swallowed
        }
        catch (BackendApiException ex)
        {
            PageError = ex.Error.Message;
        }
        catch (Exception ex)
        {
            PageError = $"刷新任务失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadTaskListAsync(CancellationToken cancellationToken)
    {
        var list = await _backendClient.GetDownloadsAsync(cancellationToken);
        if (!_downloadPageDisposed) ApplyTaskList(list.Items);
    }

    [RelayCommand]
    public async Task SearchAsync(CancellationToken cancellationToken = default)
    {
        var keyword = SearchKeyword;
        if (string.IsNullOrWhiteSpace(keyword))
        {
            PageError = "请输入搜索关键词。";
            return;
        }

        keyword = keyword.Trim();

        // 输入是 JM 编号或禁漫天堂链接时,直接精确解析,不走站点关键词搜索。
        if (JmComicService.ParseMangaId(keyword).MangaId is not null)
        {
            await SearchByJmIdAsync(keyword, cancellationToken);
            return;
        }

        _searchCts?.Cancel();
        _searchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _searchCts.Token;

        IsSearching = true;
        IsDirectMangaSelection = false;
        PageError = string.Empty;
        SearchResults.Clear();
        HasSearchResults = false;
        SearchStatusText = "搜索中...";
        SelectedSearchResult = null;

        try
        {
            const string siteKey = SiteCatalog.Key;

            var result = await _backendClient.SearchAsync(
                keyword, siteKey, 1, token);

            _searchPage = 1;
            _lastSearchPageSize = result.Items.Count;

            foreach (var item in result.Items)
            {
                SearchResults.Add(SearchResultItemViewModel.FromSearch(item));
            }

            HasSearchResults = SearchResults.Count > 0;
            SearchStatusText = HasSearchResults
                ? $"找到 {SearchResults.Count} 部漫画"
                : "未找到相关漫画，请换一个关键词试试";
            OnPropertyChanged(nameof(CanLoadMoreSearchResults));

            if (HasSearchResults)
            {
                _searchHistoryService.Add(keyword, siteKey, SiteCatalog.DisplayName, SearchResults.Count);
                LoadSearchHistory();
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("[SearchAsync] cancelled");
        }
        catch (BackendApiException ex)
        {
            _logger.LogWarning("[SearchAsync] BackendApiException: {Message}", ex.Error.Message);
            PageError = $"搜索出错: {ex.Error.Message}";
            SearchStatusText = "搜索失败";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SearchAsync] Exception: {Type}", ex.GetType().Name);
            PageError = $"搜索异常: {ex.Message}";
            SearchStatusText = "搜索失败";
        }
        finally
        {
            IsSearching = false;
        }
    }

    /// <summary>按 JM 编号或链接精确解析漫画,结果同时进入搜索结果列表与选章面板。</summary>
    private async Task SearchByJmIdAsync(string input, CancellationToken cancellationToken = default)
    {
        _searchCts?.Cancel();
        _searchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _searchCts.Token;

        IsSearching = true;
        IsDirectMangaSelection = false;
        PageError = string.Empty;
        SearchResults.Clear();
        HasSearchResults = false;
        SearchStatusText = "正在解析 JM 编号...";
        SelectedSearchResult = null;
        CurrentManga = null;

        try
        {
            var detail = await _backendClient.ResolveMangaAsync(
                new MangaResolveRequest
                {
                    Url = input,
                    SiteKey = SiteCatalog.Key,
                },
                token);

            CurrentManga = detail;
            SearchResults.Add(SearchResultItemViewModel.FromResolved(detail));
            HasSearchResults = true;
            IsDirectMangaSelection = true;
            SearchStatusText = $"已定位漫画: {detail.Title}";
            _searchHistoryService.Add(input, SiteCatalog.Key, SiteCatalog.DisplayName, 1);
            LoadSearchHistory();
            OnPropertyChanged(nameof(CanLoadMoreSearchResults));
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("[SearchByJmIdAsync] cancelled");
        }
        catch (BackendApiException ex)
        {
            _logger.LogWarning("[SearchByJmIdAsync] BackendApiException: {Message}", ex.Error.Message);
            PageError = $"搜索出错: {ex.Error.Message}";
            SearchStatusText = "搜索失败";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SearchByJmIdAsync] Exception: {Type}", ex.GetType().Name);
            PageError = $"搜索异常: {ex.Message}";
            SearchStatusText = "搜索失败";
        }
        finally
        {
            IsSearching = false;
        }
    }

    [RelayCommand]
    public async Task LoadMoreSearchResultsAsync(CancellationToken cancellationToken = default)
    {
        if (_searchCts is not null && _searchCts.IsCancellationRequested) return;

        var keyword = SearchKeyword?.Trim();
        if (string.IsNullOrWhiteSpace(keyword)) return;

        IsLoadingMore = true;
        PageError = string.Empty;

        try
        {
            const string siteKey = SiteCatalog.Key;
            var nextPage = _searchPage + 1;
            var result = await _backendClient.SearchAsync(keyword, siteKey, nextPage, cancellationToken);

            _searchPage = nextPage;
            _lastSearchPageSize = result.Items.Count;

            foreach (var item in result.Items)
            {
                SearchResults.Add(SearchResultItemViewModel.FromSearch(item));
            }

            SearchStatusText = $"找到 {SearchResults.Count} 部漫画";
            OnPropertyChanged(nameof(CanLoadMoreSearchResults));
        }
        catch (OperationCanceledException)
        {
        }
        catch (BackendApiException ex)
        {
            PageError = $"加载更多失败: {ex.Error.Message}";
        }
        catch (Exception ex)
        {
            PageError = $"加载更多异常: {ex.Message}";
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    [RelayCommand]
    public async Task SelectSearchResultAsync(SearchResultItemViewModel? item, CancellationToken cancellationToken = default)
    {
        if (item is null) return;

        _resolveCts?.Cancel();
        _resolveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _resolveCts.Token;

        SelectedSearchResult = item;
        IsResolving = true;
        PageError = string.Empty;

        try
        {
            var detail = await _backendClient.ResolveMangaAsync(
                new MangaResolveRequest
                {
                    Url = item.MangaUrl,
                    SiteKey = SiteCatalog.Key,
                },
                token);
            CurrentManga = detail;
        }
        catch (OperationCanceledException)
        {
        }
        catch (BackendApiException ex)
        {
            PageError = $"获取漫画详情失败: {ex.Error.Message}";
        }
        catch (Exception ex)
        {
            PageError = $"获取详情异常: {ex.Message}";
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsResolving = false;
            }
        }
    }

    [RelayCommand]
    public async Task ResolveDirectUrlAsync(string? url, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return;

        var input = url.Trim();
        SearchKeyword = input;

        _resolveCts?.Cancel();
        _resolveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _resolveCts.Token;

        IsResolving = true;
        IsDirectMangaSelection = false;
        PageError = string.Empty;

        try
        {
            var detail = await _backendClient.ResolveMangaAsync(
                new MangaResolveRequest
                {
                    Url = input,
                    SiteKey = SiteCatalog.Key,
                },
                token);
            CurrentManga = detail;

            // 排行榜、每周必看等页面会直接把链接带到这里。此前只更新右侧选章面板，
            // 左侧仍保留“还没有搜索结果”，所以同一漫画在点击一次搜索后界面才恢复正常。
            // 直接跳转与手动输入 JM 编号应呈现相同的搜索结果状态。
            SearchResults.Clear();
            SearchResults.Add(SearchResultItemViewModel.FromResolved(detail));
            HasSearchResults = true;
            IsDirectMangaSelection = true;
            SearchStatusText = $"已定位漫画: {detail.Title}";
            SelectedSearchResult = null;
            _searchPage = 1;
            _lastSearchPageSize = 0;
            _searchHistoryService.Add(input, SiteCatalog.Key, SiteCatalog.DisplayName, 1);
            LoadSearchHistory();
            OnPropertyChanged(nameof(CanLoadMoreSearchResults));
        }
        catch (OperationCanceledException)
        {
        }
        catch (BackendApiException ex)
        {
            PageError = $"获取漫画详情失败: {ex.Error.Message}";
        }
        catch (Exception ex)
        {
            PageError = $"获取详情异常: {ex.Message}";
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsResolving = false;
            }
        }
    }

    partial void OnIsResolvingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowChapterSelection));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowMangaContent));
        OnPropertyChanged(nameof(CanStartDownload));
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStartDownload));
        OnPropertyChanged(nameof(CanModifySelectedTasks));
        RetryVisibleFailedTasksCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsSearchingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanLoadMoreSearchResults));
    }

    partial void OnIsLoadingMoreChanged(bool value)
    {
        OnPropertyChanged(nameof(CanLoadMoreSearchResults));
    }

    partial void OnHasSearchResultsChanged(bool value)
    {
        OnPropertyChanged(nameof(CanLoadMoreSearchResults));
    }

    partial void OnIsLoadingCommentsChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCommentsList));
        OnPropertyChanged(nameof(ShowCommentsEmptyState));
        OnPropertyChanged(nameof(CanGoPreviousComments));
        OnPropertyChanged(nameof(CanGoNextComments));
    }

    partial void OnCommentsErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasCommentsError));
        OnPropertyChanged(nameof(ShowCommentsList));
        OnPropertyChanged(nameof(ShowCommentsEmptyState));
    }

    partial void OnCommentTotalChanged(int value)
    {
        OnPropertyChanged(nameof(CommentSummary));
        OnPropertyChanged(nameof(CommentPageSummary));
        OnPropertyChanged(nameof(CanGoNextComments));
    }

    partial void OnCommentPageChanged(int value)
    {
        OnPropertyChanged(nameof(CommentPageSummary));
        OnPropertyChanged(nameof(CanGoPreviousComments));
        OnPropertyChanged(nameof(CanGoNextComments));
    }

    partial void OnSelectedSearchResultChanged(SearchResultItemViewModel? value)
    {
        if (value is not null)
        {
            _ = SelectSearchResultAsync(value);
        }
    }

    public void LoadSearchHistory()
    {
        SearchHistory.Clear();
        foreach (var entry in _searchHistoryService.GetAll())
            SearchHistory.Add(entry);
        OnPropertyChanged(nameof(HasSearchHistory));
    }

    public void FilterSearchHistory(string keyword)
    {
        SearchHistory.Clear();
        foreach (var entry in _searchHistoryService.Search(keyword))
            SearchHistory.Add(entry);
        OnPropertyChanged(nameof(HasSearchHistory));
    }

    [RelayCommand]
    private void SelectHistoryEntry(SearchHistoryEntry? entry)
    {
        if (entry is null) return;
        SearchKeyword = entry.Keyword;
        _ = SearchCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void RemoveHistoryEntry(SearchHistoryEntry? entry)
    {
        if (entry is null) return;
        _searchHistoryService.Remove(entry.Keyword, entry.SiteKey);
        LoadSearchHistory();
    }

    [RelayCommand]
    private void ClearSearchHistory()
    {
        _searchHistoryService.Clear();
        LoadSearchHistory();
    }

    partial void OnCurrentMangaChanged(MangaResolveResponse? value)
    {
        CancelAndDispose(ref _commentsCts);
        Comments.Clear();
        CommentsError = string.Empty;
        CommentTotal = 0;
        CommentPage = 1;
        _dispatcherQueue.TryEnqueue(() =>
        {
            OnPropertyChanged(nameof(HasManga));
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(ShowMangaContent));
            OnPropertyChanged(nameof(CurrentMangaTitle));
            OnPropertyChanged(nameof(CurrentMangaSiteName));
            OnPropertyChanged(nameof(CurrentMangaLatestChapter));
            OnPropertyChanged(nameof(CurrentMangaCoverUrl));
            OnPropertyChanged(nameof(CurrentMangaDetailHint));
            OnPropertyChanged(nameof(CurrentMangaIdentityText));
            OnPropertyChanged(nameof(CurrentMangaAuthorText));
            OnPropertyChanged(nameof(CurrentMangaAddedAtText));
            OnPropertyChanged(nameof(CurrentMangaTagsText));
            OnPropertyChanged(nameof(CurrentMangaDescription));
            OnPropertyChanged(nameof(JmFavoriteButtonText));
            OnPropertyChanged(nameof(JmFavoriteButtonGlyph));
            OnPropertyChanged(nameof(CanToggleJmFavorite));
            OnPropertyChanged(nameof(HasMangaDetails));
            OnPropertyChanged(nameof(CurrentMangaStatsText));
            AvailableChapters.Clear();
            if (value?.Chapters is { Count: > 0 })
            {
                for (var index = 0; index < value.Chapters.Count; index++)
                {
                    var chapter = value.Chapters[index];
                    var shouldSelect = _applicationSettings.ChapterSelectionMode switch
                    {
                        ApplicationSettingsService.SelectAll => true,
                        ApplicationSettingsService.SelectLatest => index == value.Chapters.Count - 1,
                        _ => false,
                    };
                    var item = new ChapterItemViewModel
                    {
                        Title = chapter.Title,
                        Url = chapter.Url,
                        IsSelected = shouldSelect,
                    };
                    item.PropertyChanged += (_, _) =>
                    {
                        OnPropertyChanged(nameof(SelectedChapterCount));
                        OnPropertyChanged(nameof(ChapterSelectionSummary));
                        OnPropertyChanged(nameof(CanStartDownload));
                        OnPropertyChanged(nameof(DownloadButtonText));
                    };
                    AvailableChapters.Add(item);
                }
            }
            OnPropertyChanged(nameof(HasChapters));
            OnPropertyChanged(nameof(ShowChapterSelection));
            OnPropertyChanged(nameof(SelectedChapterCount));
            OnPropertyChanged(nameof(ChapterSelectionSummary));
            OnPropertyChanged(nameof(CanStartDownload));
            OnPropertyChanged(nameof(DownloadButtonText));
            OnPropertyChanged(nameof(ShowCommentsEmptyState));
            OnPropertyChanged(nameof(CanGoPreviousComments));
            OnPropertyChanged(nameof(CanGoNextComments));

            if (value is not null)
            {
                _ = RefreshCommentsAsync();
            }
        });
    }

    [RelayCommand]
    private async Task ToggleJmFavoriteAsync(CancellationToken cancellationToken = default)
    {
        var manga = CurrentManga;
        if (manga is null) return;
        if (!await EnsureJmLoginAsync(cancellationToken)) return;

        IsUpdatingJmFavorite = true;
        OnPropertyChanged(nameof(CanToggleJmFavorite));
        PageError = string.Empty;
        try
        {
            var targetState = !manga.IsFavorite;
            await _backendClient.SetJmFavoriteAsync(manga.MangaId, targetState, cancellationToken);
            manga.IsFavorite = targetState;
            NotifyJmFavoriteStateChanged();
            DownloadNotice = targetState ? "已收藏到默认收藏夹" : "已取消收藏";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            PageError = $"更新收藏失败: {ex.Message}";
        }
        finally
        {
            IsUpdatingJmFavorite = false;
            OnPropertyChanged(nameof(CanToggleJmFavorite));
        }
    }

    private async Task<bool> EnsureJmLoginAsync(CancellationToken cancellationToken)
    {
        var accountState = _backendClient.GetJmAccountState();
        if (!accountState.IsLoggedIn && _backendClient.HasSavedJmLogin)
        {
            try { accountState = await _backendClient.RestoreJmLoginAsync(cancellationToken); }
            catch { }
        }
        if (accountState.IsLoggedIn) return true;
        PageError = "请先在设置中登录 JM 账号，再使用官方收藏夹。";
        return false;
    }

    private void NotifyJmFavoriteStateChanged()
    {
        OnPropertyChanged(nameof(JmFavoriteButtonText));
        OnPropertyChanged(nameof(JmFavoriteButtonGlyph));
    }

    [RelayCommand]
    public Task RefreshCommentsAsync(CancellationToken cancellationToken = default) =>
        LoadCommentsPageAsync(CommentPage, cancellationToken);

    [RelayCommand]
    public Task PreviousCommentsPageAsync(CancellationToken cancellationToken = default) =>
        CanGoPreviousComments
            ? LoadCommentsPageAsync(CommentPage - 1, cancellationToken)
            : Task.CompletedTask;

    [RelayCommand]
    public Task NextCommentsPageAsync(CancellationToken cancellationToken = default) =>
        CanGoNextComments
            ? LoadCommentsPageAsync(CommentPage + 1, cancellationToken)
            : Task.CompletedTask;

    private async Task LoadCommentsPageAsync(int targetPage, CancellationToken cancellationToken)
    {
        var mangaUrl = CurrentManga?.MangaUrl;
        if (string.IsNullOrWhiteSpace(mangaUrl)) return;

        CancelAndDispose(ref _commentsCts);
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _commentsCts = source;
        var page = Math.Max(targetPage, 1);
        var token = source.Token;
        IsLoadingComments = true;
        CommentsError = string.Empty;
        try
        {
            var response = await _backendClient.GetMangaCommentsAsync(mangaUrl, page, token);
            token.ThrowIfCancellationRequested();
            if (!string.Equals(CurrentManga?.MangaUrl, mangaUrl, StringComparison.OrdinalIgnoreCase)) return;

            if (page > 1 && response.Items.Count == 0)
            {
                CommentsError = "这一页暂时没有评论，请返回上一页。";
                return;
            }

            Comments.Clear();
            foreach (var comment in response.Items) Comments.Add(comment);
            CommentTotal = Math.Max(response.Total, response.Items.Count);
            CommentPage = response.Page > 0 ? response.Page : page;
        }
        catch (OperationCanceledException)
        {
            // 切换漫画或离开页面时静默取消旧评论请求。
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载漫画评论失败: {MangaUrl}", mangaUrl);
            if (ReferenceEquals(_commentsCts, source))
            {
                CommentsError = "评论加载失败，请稍后重试。";
            }
        }
        finally
        {
            if (ReferenceEquals(_commentsCts, source))
            {
                IsLoadingComments = false;
            }
        }
    }

    [RelayCommand]
    private void SelectAllChapters()
    {
        foreach (var ch in AvailableChapters) ch.IsSelected = true;
    }

    [RelayCommand]
    private void DeselectAllChapters()
    {
        foreach (var ch in AvailableChapters) ch.IsSelected = false;
    }

    [RelayCommand]
    public async Task StartDownloadAsync(CancellationToken cancellationToken = default)
    {
        var downloadUrl = CurrentManga?.MangaUrl ?? SelectedSearchResult?.MangaUrl ?? "";
        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            PageError = "请先搜索并选择一部漫画。";
            return;
        }

        if (HasChapters && SelectedChapterCount == 0)
        {
            PageError = "请至少选择一个需要下载的章节。";
            return;
        }

        IsBusy = true;
        PageError = string.Empty;
        DownloadNotice = string.Empty;
        try
        {
            var selectedChapters = HasChapters
                ? AvailableChapters
                    .Where(c => c.IsSelected)
                    .Select(c => string.IsNullOrWhiteSpace(c.Url) ? c.Title : c.Url)
                    .ToList()
                : null;

            var task = await _backendClient.CreateDownloadAsync(
                new DownloadCreateRequest
                {
                    Url = downloadUrl,
                    SiteKey = SiteCatalog.Key,
                    Source = "winui",
                    Chapters = selectedChapters,
                },
                cancellationToken);

            ApplyDownloadNotice(task);

            UpsertTask(task);
            CurrentTask = VisibleTasks.FirstOrDefault(item => item.Id == task.Id) ?? SelectPreferredTask();
            _lastEventId = 0;
            OnPropertyChanged(nameof(TaskCountSummary));

            StartTaskSubscription(task.Id);
        }
        catch (OperationCanceledException)
        {
        }
        catch (BackendApiException ex)
        {
            PageError = $"创建下载任务失败: {ex.Error.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task LoadHistoryAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _backendClient.GetDownloadHistoryAsync(HistoryPage, 20, cancellationToken);
            _dispatcherQueue.TryEnqueue(() =>
            {
                foreach (var oldItem in HistoryItems)
                {
                    oldItem.PropertyChanged -= OnHistoryItemPropertyChanged;
                }
                HistoryItems.Clear();
                foreach (var item in result.Items)
                {
                    item.PropertyChanged += OnHistoryItemPropertyChanged;
                    HistoryItems.Add(item);
                }
                HistoryTotal = result.Total;
                OnPropertyChanged(nameof(HasNextHistoryPage));
                NotifyHistorySelectionChanged();
            });
        }
        catch (OperationCanceledException)
        {
            // swallowed
        }
        catch (BackendApiException ex)
        {
            PageError = ex.Error.Message;
        }
        catch (Exception ex)
        {
            PageError = $"加载历史异常: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task HistoryPrevAsync(CancellationToken cancellationToken = default)
    {
        if (HistoryPage <= 1) return;
        HistoryPage--;
        await LoadHistoryAsync(cancellationToken);
    }

    [RelayCommand]
    public async Task HistoryNextAsync(CancellationToken cancellationToken = default)
    {
        if (!HasNextHistoryPage) return;
        HistoryPage++;
        await LoadHistoryAsync(cancellationToken);
    }

    [RelayCommand]
    public async Task ClearHistoryAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _backendClient.ClearDownloadHistoryAsync(cancellationToken);
            _dispatcherQueue.TryEnqueue(() =>
            {
                foreach (var item in HistoryItems)
                {
                    item.PropertyChanged -= OnHistoryItemPropertyChanged;
                }
                HistoryItems.Clear();
                HistoryPage = 1;
                HistoryTotal = 0;
                NotifyHistorySelectionChanged();
            });
        }
        catch (OperationCanceledException)
        {
            // swallowed
        }
        catch (BackendApiException ex)
        {
            PageError = ex.Error.Message;
        }
        catch (Exception ex)
        {
            PageError = $"清除历史异常: {ex.Message}";
        }
    }

    [RelayCommand]
    public void ToggleBatchMode()
    {
        IsBatchMode = !IsBatchMode;
        if (!IsBatchMode)
        {
            DeselectAllTasks();
        }
    }

    [RelayCommand]
    public void SelectAllTasks()
    {
        foreach (var task in VisibleTasks)
        {
            task.IsSelected = true;
        }
    }

    [RelayCommand]
    public void DeselectAllTasks()
    {
        foreach (var task in Tasks) ClearTaskSelection(task);
    }

    [RelayCommand]
    public void SelectAllHistory()
    {
        foreach (var item in HistoryItems)
        {
            item.IsSelected = true;
        }
    }

    [RelayCommand]
    public void DeselectAllHistory()
    {
        foreach (var item in HistoryItems)
        {
            item.IsSelected = false;
        }
    }

    public async Task DeleteHistoryItemsAsync(
        IReadOnlyCollection<string> historyIds,
        CancellationToken cancellationToken = default)
    {
        var ids = historyIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (ids.Count == 0)
        {
            return;
        }

        IsBusy = true;
        PageError = string.Empty;
        try
        {
            var removed = await _backendClient.DeleteDownloadHistoryAsync(ids, cancellationToken);
            if (removed > 0)
            {
                if (HistoryPage > 1 && removed >= HistoryItems.Count)
                {
                    HistoryPage--;
                }
                await LoadHistoryAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (BackendApiException ex)
        {
            PageError = ex.Error.Message;
        }
        catch (Exception ex)
        {
            PageError = $"删除历史记录异常：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OnHistoryItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadHistoryItem.IsSelected))
        {
            NotifyHistorySelectionChanged();
        }
    }

    private void NotifyHistorySelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedHistoryCount));
        OnPropertyChanged(nameof(HasSelectedHistory));
        OnPropertyChanged(nameof(SelectedHistorySummary));
    }

    [RelayCommand]
    public void SelectAllCurrentTaskChapters()
    {
        if (CurrentTask is null) return;
        foreach (var chapter in CurrentTask.Chapters)
        {
            chapter.IsSelected = true;
        }
    }

    [RelayCommand]
    public void DeselectAllCurrentTaskChapters()
    {
        if (CurrentTask is null) return;
        foreach (var chapter in CurrentTask.Chapters)
        {
            chapter.IsSelected = false;
        }
    }

    public int SelectedTaskCount => VisibleTasks.Count(t => t.IsSelected);

    public int SelectedDownloadChapterCount => VisibleTasks.Sum(task => task.SelectedChapterCount);

    public int SelectedBatchItemCount => SelectedTaskCount + SelectedDownloadChapterCount;

    public string SelectedBatchSummary =>
        $"已选 {SelectedTaskCount} 个任务 · {SelectedDownloadChapterCount} 个章节";

    public bool HasSelectedTasks => SelectedBatchItemCount > 0;

    partial void OnIsBatchModeChanged(bool value)
    {
        foreach (var task in Tasks)
        {
            task.IsBatchMode = value;
        }
        NotifyBatchSelectionChanged();
    }

    [RelayCommand]
    public async Task BatchStopAsync(CancellationToken cancellationToken = default)
    {
        var selectedTaskIds = VisibleTasks.Where(task => task.IsSelected).Select(task => task.Id).ToHashSet(StringComparer.Ordinal);
        var selectedChapterGroups = VisibleTasks
            .Where(task => !selectedTaskIds.Contains(task.Id) && task.HasSelectedChapters)
            .Select(task => new
            {
                Task = task,
                ChapterIds = task.Chapters.Where(chapter => chapter.IsSelected).Select(chapter => chapter.Id).ToList(),
            })
            .ToList();
        if (selectedTaskIds.Count == 0 && selectedChapterGroups.Count == 0)
        {
            PageError = "请先选择要停止的任务或章节。";
            return;
        }

        IsBusy = true;
        PageError = string.Empty;
        try
        {
            var failedCount = 0;
            if (selectedTaskIds.Count > 0)
            {
                var result = await _backendClient.BatchStopDownloadsAsync(selectedTaskIds.ToList(), cancellationToken);
                failedCount += result.Failed.Count;
                foreach (var taskId in result.Stopped)
                {
                    var refreshed = await _backendClient.GetDownloadAsync(taskId, cancellationToken);
                    UpsertTask(refreshed);
                }
            }

            foreach (var group in selectedChapterGroups)
            {
                var result = await _backendClient.BatchStopChaptersAsync(
                    group.Task.Id,
                    group.ChapterIds,
                    cancellationToken);
                failedCount += result.Failed.Count;
                var refreshed = await _backendClient.GetDownloadAsync(group.Task.Id, cancellationToken);
                UpsertTask(refreshed);
            }

            if (failedCount > 0)
            {
                PageError = $"{failedCount} 个已完成或不可控制的项目未能停止。";
            }
            NotifyBatchSelectionChanged();
        }
        catch (OperationCanceledException)
        {
            // swallowed
        }
        catch (BackendApiException ex)
        {
            PageError = ex.Error.Message;
        }
        catch (Exception ex)
        {
            PageError = $"批量停止异常: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task BatchDeleteAsync(CancellationToken cancellationToken = default)
    {
        var selectedTaskIds = VisibleTasks.Where(task => task.IsSelected).Select(task => task.Id).ToHashSet(StringComparer.Ordinal);
        var selectedChapterGroups = VisibleTasks
            .Where(task => !selectedTaskIds.Contains(task.Id) && task.HasSelectedChapters)
            .Select(task => new
            {
                Task = task,
                ChapterIds = task.Chapters.Where(chapter => chapter.IsSelected).Select(chapter => chapter.Id).ToList(),
            })
            .ToList();
        if (selectedTaskIds.Count == 0 && selectedChapterGroups.Count == 0)
        {
            PageError = "请先选择要删除的任务或章节。";
            return;
        }

        IsBusy = true;
        PageError = string.Empty;
        try
        {
            var failedCount = 0;
            if (selectedTaskIds.Count > 0)
            {
                var result = await _backendClient.BatchDeleteDownloadsAsync(selectedTaskIds.ToList(), cancellationToken);
                failedCount += result.Failed.Count;
                foreach (var taskId in result.Deleted)
                {
                    RemoveTaskRecord(taskId);
                }
            }

            foreach (var group in selectedChapterGroups)
            {
                var result = await _backendClient.BatchDeleteChaptersAsync(
                    group.Task.Id,
                    group.ChapterIds,
                    cancellationToken);
                failedCount += result.Failed.Count;
                if (result.RemovedTasks.Contains(group.Task.Id))
                {
                    RemoveTaskRecord(group.Task.Id);
                }
                else
                {
                    var refreshed = await _backendClient.GetDownloadAsync(group.Task.Id, cancellationToken);
                    UpsertTask(refreshed);
                }
            }

            if (failedCount > 0)
            {
                PageError = $"{failedCount} 个项目未能删除；请先停止未结束的任务，等待下载退出后再删除。";
            }
            if (CurrentTask is not null && !Tasks.Contains(CurrentTask))
            {
                CurrentTask = SelectPreferredTask();
            }
            OnPropertyChanged(nameof(TaskCountSummary));
            NotifyBatchSelectionChanged();
        }
        catch (OperationCanceledException)
        {
            // swallowed
        }
        catch (BackendApiException ex)
        {
            PageError = ex.Error.Message;
        }
        catch (Exception ex)
        {
            PageError = $"批量删除异常: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public Task RefreshBackendAsync(CancellationToken cancellationToken = default)
        => _shellViewModel.RefreshHealthAsync(cancellationToken);

    [RelayCommand(CanExecute = nameof(CanPause))]
    public Task PauseAsync(CancellationToken cancellationToken = default)
        => ExecuteTaskMutationAsync(_backendClient.PauseDownloadAsync, cancellationToken);

    [RelayCommand(CanExecute = nameof(CanResume))]
    public Task ResumeAsync(CancellationToken cancellationToken = default)
        => ExecuteTaskMutationAsync(_backendClient.ResumeDownloadAsync, cancellationToken);

    [RelayCommand(CanExecute = nameof(CanRetryCurrentTask))]
    public async Task RetryCurrentTaskAsync(CancellationToken cancellationToken = default)
    {
        var taskId = CurrentTaskId;
        if (string.IsNullOrWhiteSpace(taskId)) return;
        PageError = string.Empty;
        try
        {
            await _backendClient.RetryDownloadAsync(taskId, cancellationToken);
            var refreshed = await _backendClient.GetDownloadAsync(taskId, cancellationToken);
            UpsertTask(refreshed);
            if (CurrentTaskId == taskId) StartTaskSubscription(taskId);
        }
        catch (OperationCanceledException)
        {
        }
        catch (BackendApiException ex)
        {
            PageError = $"重试失败：{ex.Error.Message}";
        }
        catch (Exception ex)
        {
            PageError = $"重试失败：{ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanRetryVisibleFailedTasks))]
    public async Task RetryVisibleFailedTasksAsync(CancellationToken cancellationToken = default)
    {
        if (!CanRetryVisibleFailedTasks) return;

        // The requested scope is fixed before retries change statuses or the displayed list.
        var ids = VisibleFailedTasks.Select(task => task.Id).ToArray();
        var started = new HashSet<string>(StringComparer.Ordinal);
        var unavailable = 0;
        var errors = new List<string>();
        IsBusy = true;
        PageError = string.Empty;
        DownloadNotice = string.Empty;
        try
        {
            foreach (var id in ids)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var result = await _backendClient.RetryDownloadAsync(id, cancellationToken);
                    if (result.RetryStarted) started.Add(id);
                    else unavailable++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex) { errors.Add(ex.Message); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            try
            {
                if (!_downloadPageDisposed)
                {
                    await LoadTaskListAsync(CancellationToken.None);
                    if (started.Contains(CurrentTaskId)) StartTaskSubscription(CurrentTaskId);
                }
            }
            catch (Exception ex) { errors.Add($"刷新任务失败：{ex.Message}"); }
            finally { IsBusy = false; }
        }

        if (_downloadPageDisposed) return;
        DownloadNotice = $"已重试 {started.Count} 个任务" +
            (unavailable > 0 ? $"，{unavailable} 个任务的状态已变化" : string.Empty) +
            (cancellationToken.IsCancellationRequested ? "，其余操作已取消。" : "。");
        if (errors.Count > 0)
            PageError = $"{errors.Count} 项操作遇到问题。{errors[0]}";
    }

    public async Task<bool> RetryHistoryItemAsync(string historyId, CancellationToken cancellationToken = default)
    {
        var history = HistoryItems.FirstOrDefault(item => item.Id == historyId);
        if (history?.CanRetry != true) return false;

        history.IsRetrying = true;
        PageError = string.Empty;
        try
        {
            var failedChapters = history.FailureDetails
                .Select(detail => string.IsNullOrWhiteSpace(detail.ChapterId) ? detail.Title : detail.ChapterId)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var task = await _backendClient.CreateDownloadAsync(
                new DownloadCreateRequest
                {
                    Url = history.Url,
                    SiteKey = string.IsNullOrWhiteSpace(history.SiteKey) ? SiteCatalog.Key : history.SiteKey,
                    Source = "history-retry",
                    Chapters = failedChapters.Count > 0 ? failedChapters : null,
                },
                cancellationToken);

            UpsertTask(task);
            CurrentTask = VisibleTasks.FirstOrDefault(item => item.Id == task.Id) ?? SelectPreferredTask();
            OnPropertyChanged(nameof(TaskCountSummary));
            DownloadNotice = failedChapters.Count > 0
                ? $"正在重试《{history.DisplayTitle}》的 {failedChapters.Count} 个失败章节。"
                : $"正在重新检查《{history.DisplayTitle}》的缺失章节。";
            StartTaskSubscription(task.Id);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (BackendApiException ex)
        {
            PageError = $"重试失败：{ex.Error.Message}";
            return false;
        }
        catch (Exception ex)
        {
            PageError = $"重试失败：{ex.Message}";
            return false;
        }
        finally
        {
            history.IsRetrying = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanChangeQueuePriority))]
    private Task ToggleQueuePriorityAsync(CancellationToken cancellationToken = default)
    {
        if (CurrentTask is not { CanChangeQueuePriority: true } item) return Task.CompletedTask;
        PageError = string.Empty;
        var prioritize = item.QueuePriority == 0;
        return ExecuteTaskMutationAsync((taskId, token) => _backendClient.SetDownloadPriorityAsync(taskId, prioritize, token),
            cancellationToken);
    }

    private bool CanChangeQueuePriority() => CurrentTask?.CanChangeQueuePriority == true;

    [RelayCommand(CanExecute = nameof(CanStop))]
    public Task StopAsync(CancellationToken cancellationToken = default)
        => ExecuteTaskMutationAsync(_backendClient.StopDownloadAsync, cancellationToken);

    private bool CanPause()
        => CurrentTask is not null && CurrentTask.Status is "running" or "dispatched";

    private bool CanResume()
        => CurrentTask is not null && CurrentTask.Status is "paused" or "pausing" or "stopping" or "stopped";

    private bool CanRetryCurrentTask()
        => CurrentTask?.CanRetryFailures == true;

    private bool CanStop()
        => CurrentTask is not null && CurrentTask.Status is "pending" or "scheduled" or "running" or "paused" or "pausing" or "dispatched";

    partial void OnCurrentTaskChanged(DownloadTaskItemViewModel? value)
    {
        CurrentTaskId = value?.Id ?? string.Empty;
        NotifyTaskControlCanExecuteChanged();
        OnPropertyChanged(nameof(HasCurrentTask));
    }

    private void NotifyTaskControlCanExecuteChanged()
    {
        PauseCommand.NotifyCanExecuteChanged();
        ResumeCommand.NotifyCanExecuteChanged();
        RetryCurrentTaskCommand.NotifyCanExecuteChanged();
        ToggleQueuePriorityCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
    }

    private void StartTaskSubscription(string taskId)
    {
        if (_downloadPageDisposed || string.IsNullOrWhiteSpace(taskId)) return;
        CancelAndDispose(ref _subscriptionCts);
        _lastEventId = 0;
        _subscriptionCts = new CancellationTokenSource();
        _ = SubscribeToTaskAsync(taskId, _subscriptionCts.Token);
    }

    private async Task ExecuteTaskMutationAsync(
        Func<string, CancellationToken, Task<DownloadActionResponse>> mutation, CancellationToken cancellationToken)
    {
        var taskId = CurrentTaskId;
        if (string.IsNullOrWhiteSpace(taskId)) return;

        try
        {
            await mutation(taskId, cancellationToken);
            var refreshed = await _backendClient.GetDownloadAsync(taskId, cancellationToken);
            UpsertTask(refreshed);
        }
        catch (OperationCanceledException)
        {
            // swallowed
        }
        catch (BackendApiException ex)
        {
            PageError = ex.Error.Message;
        }
        catch (Exception ex)
        {
            PageError = $"操作异常: {ex.Message}";
        }
    }

    private async Task SubscribeToTaskAsync(string taskId, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var stateEvent in _eventStream.SubscribeAsync(taskId, _lastEventId, cancellationToken))
            {
                _lastEventId = Math.Max(_lastEventId, stateEvent.EventId);
                ApplyEvent(stateEvent);
            }
        }
        catch (OperationCanceledException)
        {
            // swallowed
        }
        catch (BackendApiException ex)
        {
            if (cancellationToken.IsCancellationRequested || _removedTaskIds.Contains(taskId)) return;
            PageError = ex.Error.Message;
        }
        catch (Exception ex)
        {
            if (cancellationToken.IsCancellationRequested || _removedTaskIds.Contains(taskId)) return;
            PageError = $"任务状态订阅异常: {ex.Message}";
            var snapshot = await _backendClient.GetDownloadAsync(taskId, CancellationToken.None);
            UpsertTask(snapshot);
        }
    }

    private void ApplyEvent(DownloadStateEvent stateEvent)
    {
        if (string.IsNullOrWhiteSpace(stateEvent.JsonPayload))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(stateEvent.JsonPayload);
            var root = document.RootElement;

            // The in-process event stream sends the full task object directly,
            // or wrapped in a "payload" key for named events.
            var taskElement = root.TryGetProperty("payload", out var payload) ? payload : root;
            var dto = taskElement.Deserialize<DownloadTaskDto>(_jsonOptions);
            if (dto is null)
            {
                return;
            }

            _dispatcherQueue.TryEnqueue(() =>
            {
                if (_downloadPageDisposed || _removedTaskIds.Contains(dto.Id)) return;
                UpsertTask(dto);
                ApplyDownloadNotice(dto);
                if (CurrentTask is null)
                {
                    CurrentTask = SelectPreferredTask();
                }
            });
        }
        catch (JsonException)
        {
            // Ignore malformed task-state payloads.
        }
    }

    private void UpsertTask(DownloadTaskDto dto)
    {
        if (_removedTaskIds.Contains(dto.Id)) return;
        var existing = Tasks.FirstOrDefault(item => string.Equals(item.Id, dto.Id, StringComparison.Ordinal));
        if (existing is null)
        {
            var vm = DownloadTaskItemViewModel.FromDto(dto);
            vm.IsBatchMode = IsBatchMode;
            AttachTaskSelectionHandlers(vm);
            Tasks.Insert(0, vm);
            OnPropertyChanged(nameof(TaskCountSummary));
            return;
        }

        var affectsList = existing.Status != dto.Status || existing.MangaTitle != dto.MangaTitle || existing.Url != dto.Url;
        existing.UpdateFrom(dto);
        if (affectsList) RefreshVisibleTasks();
        if (ReferenceEquals(existing, CurrentTask))
        {
            NotifyTaskControlCanExecuteChanged();
        }
    }

    private void RemoveTaskRecord(string taskId)
    {
        _removedTaskIds.Add(taskId);
        if (CurrentTaskId == taskId) CancelAndDispose(ref _subscriptionCts);
        var task = Tasks.FirstOrDefault(item => item.Id == taskId);
        if (task is null) return;
        task.PropertyChanged -= OnTaskSelectionPropertyChanged;
        Tasks.Remove(task);
    }

    internal void ApplyDownloadNotice(DownloadTaskDto dto)
    {
        if (dto.LocalSkippedChapterCount <= 0) return;

        var missingCount = Math.Max(0, dto.RequestedChapterCount - dto.LocalSkippedChapterCount);
        if (missingCount == 0 || string.Equals(dto.StatusText, "本地已下载，已跳过", StringComparison.Ordinal))
        {
            DownloadNotice = $"《{dto.MangaTitle}》所选章节本地已存在，已跳过重复下载。";
        }
        else
        {
            DownloadNotice = $"《{dto.MangaTitle}》本地已有 {dto.LocalSkippedChapterCount} 章，仅补下载缺少的 {missingCount} 章。";
        }
    }

    private void AttachTaskSelectionHandlers(DownloadTaskItemViewModel task)
    {
        task.PropertyChanged += OnTaskSelectionPropertyChanged;
    }

    private void OnTaskSelectionPropertyChanged(
        object? sender,
        System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DownloadTaskItemViewModel.IsSelected)
            or nameof(DownloadTaskItemViewModel.SelectedChapterCount))
        {
            NotifyBatchSelectionChanged();
        }
    }

    private void NotifyBatchSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedTaskCount));
        OnPropertyChanged(nameof(SelectedDownloadChapterCount));
        OnPropertyChanged(nameof(SelectedBatchItemCount));
        OnPropertyChanged(nameof(SelectedBatchSummary));
        OnPropertyChanged(nameof(HasSelectedTasks));
        OnPropertyChanged(nameof(CanModifySelectedTasks));
    }

    internal void SelectTask(string taskId)
    {
        if (VisibleTasks.FirstOrDefault(task => task.Id == taskId) is { } task)
            CurrentTask = task;
    }

    private DownloadTaskItemViewModel? SelectPreferredTask()
    {
        static int Rank(DownloadTaskItemViewModel item)
        {
            return item.Status switch
            {
                "running" => 0,
                "paused" => 1,
                "dispatched" => 2,
                "stopping" => 3,
                "failed" => 4,
                "partial" => 5,
                "failed_to_dispatch" => 6,
                _ => 7,
            };
        }

        return VisibleTasks
            .OrderBy(Rank)
            .ThenByDescending(item => item.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }
}

