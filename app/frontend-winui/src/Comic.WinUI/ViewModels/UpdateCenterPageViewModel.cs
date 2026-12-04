using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Comic.WinUI.Models;
using Comic.WinUI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Comic.WinUI.ViewModels;

public partial class UpdateCenterPageViewModel : ObservableObject
{
    private readonly BackendClient _backendClient;
    private int _checkRun;

    public ObservableCollection<UpdateCenterItemViewModel> Items { get; } = [];

    [ObservableProperty] public partial bool IsChecking { get; set; }
    [ObservableProperty] public partial bool IsDownloading { get; set; }
    [ObservableProperty] public partial bool HasChecked { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = "点击“检查更新”扫描本地书库。";
    [ObservableProperty] public partial string ErrorMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial int CheckedCount { get; set; }
    [ObservableProperty] public partial int FailedCount { get; set; }
    [ObservableProperty] public partial int CheckScopeIndex { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CheckProgressText))]
    public partial int ProcessedCount { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFindingBooks))]
    [NotifyPropertyChangedFor(nameof(CheckProgressText))]
    public partial int CheckTotal { get; set; }
    [ObservableProperty] public partial string EmptyResultText { get; set; } = string.Empty;

    public bool CanCheckUpdates => !IsChecking && !IsDownloading;
    public bool IsFindingBooks => CheckTotal == 0;
    public string CheckProgressText => IsFindingBooks ? "正在查找可检查的作品…" : $"已检查 {ProcessedCount} / {CheckTotal} 部";
    public string ManageFollowsText => $"管理关注（{_backendClient.LibraryFollows.Count}）";

    public bool HasItems => Items.Count > 0;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool ShowInitialState => !HasChecked && !IsChecking;
    public bool ShowEmptyState => HasChecked && !IsChecking && !HasItems;
    public int SelectedUpdateCount => Items.Count(item => item.IsSelected && !item.IsQueued);
    public int SelectedChapterCount => Items.Where(item => item.IsSelected && !item.IsQueued).Sum(item => item.MissingCount);
    public bool CanDownloadSelected => !IsChecking && !IsDownloading && SelectedUpdateCount > 0;
    public string SelectionSummary => SelectedUpdateCount == 0
        ? "未选择更新"
        : $"已选择 {SelectedUpdateCount} 部 · 共 {SelectedChapterCount} 章";

    public event EventHandler<string>? OpenMangaRequested;
    public event EventHandler? OpenDownloadsRequested;

    public UpdateCenterPageViewModel(BackendClient backendClient)
    {
        _backendClient = backendClient;
        Items.CollectionChanged += (_, _) => NotifyCollectionStateChanged();
    }

    partial void OnIsCheckingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInitialState));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(CanCheckUpdates));
        CheckUpdatesCommand.NotifyCanExecuteChanged();
        NotifySelectionChanged();
    }

    partial void OnIsDownloadingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCheckUpdates));
        CheckUpdatesCommand.NotifyCanExecuteChanged();
        NotifySelectionChanged();
    }

    partial void OnCheckScopeIndexChanged(int value)
    {
        HasChecked = false;
        ErrorMessage = string.Empty;
        StatusText = value == 1 ? "点击“检查更新”检查关注的本地漫画。" : "点击“检查更新”扫描本地书库。";
        Items.Clear();
    }

    internal IReadOnlyList<FollowedManga> GetFollowedManga() => _backendClient.LibraryFollows.GetFollows();

    internal void RefreshFollowList()
    {
        OnPropertyChanged(nameof(ManageFollowsText));
        if (CheckScopeIndex != 1 || Items.Count == 0 || IsChecking) return;
        var followed = _backendClient.LibraryFollows.GetFollowedIds();
        var removed = Items.Where(item => LibraryFollowService.GetMangaId(item.MangaUrl) is not { } id
            || !followed.Contains(id)).ToArray();
        if (removed.Length == 0) return;
        foreach (var item in removed) Items.Remove(item);
        StatusText = "关注已更新，可重新检查关注的漫画。";
        if (!HasItems) HasChecked = false;
    }

    internal void RemoveFollow(FollowedManga manga)
    {
        _backendClient.LibraryFollows.SetFollowing(manga.MangaId, manga.Title, following: false);
        RefreshFollowList();
    }
    partial void OnHasCheckedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInitialState));
        OnPropertyChanged(nameof(ShowEmptyState));
    }
    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));

    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanCheckUpdates))]
    public async Task CheckUpdatesAsync(CancellationToken cancellationToken = default)
    {
        if (!CanCheckUpdates) return;
        var run = ++_checkRun;
        var onlyFollowed = CheckScopeIndex == 1;
        CheckTotal = 0;
        ProcessedCount = 0;
        IsChecking = true;
        ErrorMessage = string.Empty;
        StatusText = onlyFollowed ? "正在检查关注的本地漫画…" : "正在检查本地书库…";
        var progress = new Progress<LibraryUpdateCheckProgress>(value =>
        {
            if (!IsChecking || run != _checkRun) return;
            CheckTotal = value.Total;
            ProcessedCount = Math.Max(ProcessedCount, value.Checked);
        });
        try
        {
            var response = await _backendClient.CheckLibraryUpdatesAsync(onlyFollowed, progress, cancellationToken);
            CheckedCount = response.CheckedCount;
            FailedCount = response.FailedCount;
            var failedRoots = response.Items.Where(item => item.CheckFailed).Select(item => item.RootDir)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var retained = Items.Where(item => failedRoots.Contains(item.RootDir)).ToArray();
            foreach (var item in retained)
                if (!item.IsQueued) item.StatusText = "本次检查失败，显示上一次结果。";
            var updates = response.Items.Where(item => item.HasUpdate).Select(update => new UpdateCenterItemViewModel(
                update,
                QueueDownloadAndOpenDownloadsAsync,
                item => OpenMangaRequested?.Invoke(this, item.MangaUrl),
                NotifySelectionChanged));
            var ordered = updates.Concat(retained).OrderByDescending(item => item.MissingCount)
                .ThenBy(item => item.Title, StringComparer.CurrentCulture).ToArray();
            Items.Clear();
            foreach (var item in ordered) Items.Add(item);

            UpdateCheckSummary(response, onlyFollowed, retained.Length);
            HasChecked = true;
        }
        catch (OperationCanceledException)
        {
            StatusText = HasChecked ? "检查已取消，保留上一次结果。" : "检查已取消。";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"检查更新失败：{ex.Message}";
            StatusText = HasChecked ? "检查未完成，保留上一次结果。" : "检查未完成。";
        }
        finally
        {
            IsChecking = false;
            RefreshFollowList();
        }
    }

    private void UpdateCheckSummary(LibraryCheckUpdatesResponse response, bool onlyFollowed, int retainedCount)
    {
        if (CheckedCount == 0)
        {
            EmptyResultText = onlyFollowed
                ? _backendClient.LibraryFollows.Count == 0 ? "还没有关注的作品" : "当前书库没有可检查的关注作品"
                : "当前书库没有可检查的作品";
            StatusText = EmptyResultText + "。";
            return;
        }

        var failed = response.Items.Where(item => item.CheckFailed).ToArray();
        if (failed.Length > 0)
        {
            var titles = string.Join("、", failed.Take(3).Select(item => item.Title));
            var more = failed.Length > 3 ? $"等 {FailedCount} 部" : string.Empty;
            ErrorMessage = $"检查失败：{titles}{more}。可稍后重新检查。";
        }

        EmptyResultText = FailedCount switch
        {
            0 => "当前没有需要补下载的新章节",
            _ when FailedCount == CheckedCount => "这次检查没有取得作品资料",
            _ => "检查成功的作品暂无新章节",
        };
        var failureText = FailedCount > 0 ? $"，{FailedCount} 部检查失败" : string.Empty;
        var retainedText = retainedCount > 0 ? $"，保留 {retainedCount} 部的上次结果" : string.Empty;
        var updatedCount = response.Items.Count(item => item.HasUpdate);
        StatusText = $"已检查 {CheckedCount} 部，发现 {updatedCount} 部有更新{failureText}{retainedText}。";
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in Items.Where(item => !item.IsQueued)) item.IsSelected = true;
    }

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var item in Items) item.IsSelected = false;
    }

    [RelayCommand(CanExecute = nameof(CanDownloadSelected))]
    private async Task DownloadSelectedAsync()
    {
        if (!CanDownloadSelected) return;
        IsDownloading = true;
        ErrorMessage = string.Empty;
        var queued = 0;
        var failed = 0;
        foreach (var item in Items.Where(item => item.IsSelected && !item.IsQueued).ToList())
        {
            if (await QueueDownloadAsync(item)) queued++;
            else failed++;
        }
        IsDownloading = false;
        StatusText = failed == 0
            ? $"已为 {queued} 部漫画创建补下载任务。"
            : $"已创建 {queued} 个任务，{failed} 部创建失败。";
        if (failed > 0) ErrorMessage = "部分补下载任务创建失败，请查看对应作品的状态提示。";
        if (queued > 0) OpenDownloadsRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenDownloads() => OpenDownloadsRequested?.Invoke(this, EventArgs.Empty);

    private async Task<bool> QueueDownloadAndOpenDownloadsAsync(UpdateCenterItemViewModel item)
    {
        var queued = await QueueDownloadAsync(item);
        if (queued) OpenDownloadsRequested?.Invoke(this, EventArgs.Empty);
        return queued;
    }

    private async Task<bool> QueueDownloadAsync(UpdateCenterItemViewModel item)
    {
        if (item.IsBusy || item.IsQueued || item.MissingCount == 0) return false;
        item.IsBusy = true;
        item.StatusText = "正在创建任务...";
        try
        {
            await _backendClient.CreateDownloadAsync(new DownloadCreateRequest
            {
                Url = item.MangaUrl,
                SiteKey = SiteCatalog.Key,
                Source = "update-center",
                Chapters = item.MissingChapters
                    .Select(chapter => string.IsNullOrWhiteSpace(chapter.Url) ? chapter.Title : chapter.Url)
                    .ToList(),
            });
            item.IsQueued = true;
            item.IsSelected = false;
            item.StatusText = "已加入下载任务";
            return true;
        }
        catch (Exception ex)
        {
            item.StatusText = $"创建失败：{ex.Message}";
            return false;
        }
        finally
        {
            item.IsBusy = false;
            NotifySelectionChanged();
        }
    }

    private void NotifyCollectionStateChanged()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(ShowEmptyState));
        NotifySelectionChanged();
    }

    private void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedUpdateCount));
        OnPropertyChanged(nameof(SelectedChapterCount));
        OnPropertyChanged(nameof(CanDownloadSelected));
        OnPropertyChanged(nameof(SelectionSummary));
        DownloadSelectedCommand.NotifyCanExecuteChanged();
    }
}

public partial class UpdateCenterItemViewModel : ObservableObject
{
    private readonly LibraryUpdateItem _item;
    private readonly Action _selectionChanged;

    public string Title => _item.Title;
    internal string RootDir => _item.RootDir;
    public string MangaUrl => _item.MangaUrl;
    public string CoverUrl => _item.CoverUrl;
    public string AuthorText => string.IsNullOrWhiteSpace(_item.Author) ? "作者：未知" : $"作者：{_item.Author}";
    public int LocalChapterCount => _item.LocalChapterCount;
    public int RemoteChapterCount => _item.RemoteChapterCount;
    public int MissingCount => _item.MissingChapters.Count;
    public string ChapterCountText => $"本地 {LocalChapterCount} 章 · 官方 {RemoteChapterCount} 章 · 新增 {MissingCount} 章";
    public string MissingChapterText => string.Join("、", _item.MissingChapters
        .TakeLast(3)
        .Select(chapter => chapter.Title));
    public string LatestChapterText => string.IsNullOrWhiteSpace(_item.LatestChapter)
        ? string.Empty
        : $"最新：{_item.LatestChapter}";
    public System.Collections.Generic.IReadOnlyList<MangaChapterDto> MissingChapters => _item.MissingChapters;

    [ObservableProperty] public partial bool IsSelected { get; set; } = true;
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool IsQueued { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;

    public bool CanDownload => !IsBusy && !IsQueued && MissingCount > 0;
    public IAsyncRelayCommand DownloadCommand { get; }
    public ICommand OpenMangaCommand { get; }

    public UpdateCenterItemViewModel(
        LibraryUpdateItem item,
        Func<UpdateCenterItemViewModel, Task<bool>> download,
        Action<UpdateCenterItemViewModel> openManga,
        Action selectionChanged)
    {
        _item = item;
        _selectionChanged = selectionChanged;
        DownloadCommand = new AsyncRelayCommand(async () => await download(this), () => CanDownload);
        OpenMangaCommand = new RelayCommand(() => openManga(this));
    }

    partial void OnIsSelectedChanged(bool value) => _selectionChanged();
    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDownload));
        DownloadCommand.NotifyCanExecuteChanged();
    }
    partial void OnIsQueuedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDownload));
        DownloadCommand.NotifyCanExecuteChanged();
    }
}
