using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Comic.WinUI.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Comic.WinUI.Services.Native;

/// <summary>
/// 下载调度服务:管理下载任务的生命周期(创建/暂停/继续/停止/删除)、
/// 章节下载执行、进度统计与下载历史持久化。
/// </summary>
public sealed partial class DownloadSchedulerService : IDisposable
{
    private const string TemporaryChapterPrefix = ".下载中_";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = SnakeCaseNamingPolicy.Instance,
        WriteIndented = true,
    };

    private readonly JmComicService _jmComic;
    private readonly LibraryStorageService _library;
    private readonly ApplicationSettingsService? _applicationSettings;
    private readonly ILogger<DownloadSchedulerService> _logger;
    private readonly ConcurrentDictionary<string, NativeDownloadTask> _downloads = [];
    private readonly object _createLock = new();
    private bool _libraryMaintenance;
    // 任务号是 Guid 前 8 位,没有时间序,不能拿来排序。这里单独记创建次序。
    private readonly ConcurrentDictionary<string, long> _creationOrder = [];
    private long _creationSequence;
    private readonly object _historyLock = new();
    private readonly List<DownloadHistoryItem> _history;
    private string _historyFile;
    private readonly DownloadBatchTracker _batch = new(TimeProvider.System);
    private readonly DynamicDownloadTaskGate _taskGate;
    private long _queuePrioritySequence;
    private readonly DownloadScheduleWaiter _scheduleWaiter = new();
    private readonly DownloadBandwidthLimiter _bandwidthLimiter = new();

    public DownloadSchedulerService(
        JmComicService jmComic,
        LibraryStorageService library,
        ApplicationSettingsService? applicationSettings = null,
        ILogger<DownloadSchedulerService>? logger = null)
    {
        _jmComic = jmComic;
        _library = library;
        _applicationSettings = applicationSettings;
        _logger = logger ?? NullLogger<DownloadSchedulerService>.Instance;
        _taskGate = new(() => _applicationSettings?.MaxConcurrentDownloadTasks ?? 2);
        _historyFile = Path.Combine(StateDirectory, "task_history.json");
        _history = LoadHistory();
        if (_applicationSettings is not null)
        {
            _applicationSettings.DownloadPlanChanged += OnDownloadPlanChanged;
            _applicationSettings.DownloadNotificationChanged += OnDownloadNotificationChanged;
            OnDownloadPlanChanged(this, EventArgs.Empty);
        }
        RestoreQueue();
        _queueTimer = new Timer(_ => SaveQueue(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    private void OnDownloadPlanChanged(object? sender, EventArgs args)
    {
        _scheduleWaiter.Update(_applicationSettings!.DownloadScheduleEnabled, _applicationSettings.DownloadScheduleTime);
        _taskGate.NotifyLimitChanged();
    }

    private void OnDownloadNotificationChanged(object? sender, EventArgs args) => _batch.ClearFinished();

    private string StateDirectory => Path.Combine(_library.StorageRoot, ".comic_state");

    private string HistoryFile => _historyFile;

    internal void PrepareStorageStateDirectory() => Directory.CreateDirectory(StateDirectory);

    public static bool IsTerminal(string status) => status is "completed" or "failed" or "partial" or "stopped";

    public bool HasActiveTasks() => _downloads.Values.Any(state => !IsTerminal(CloneTask(state).Status));

    internal DownloadBatchResult? TakeReadyDownloadBatch() => _batch.TakeReady();

    internal TrayDownloadStatus GetTrayDownloadStatus()
    {
        var running = 0;
        var waiting = 0;
        var needsAttention = 0;
        foreach (var state in _downloads.Values)
        {
            lock (state.Gate)
            {
                switch (state.Dto.Status)
                {
                    case "running":
                    case "pausing":
                    case "stopping":
                        running++;
                        break;
                    case "pending":
                    case "scheduled":
                    case "paused":
                        waiting++;
                        break;
                    case "failed":
                    case "partial":
                        needsAttention++;
                        break;
                }
            }
        }
        return new(running, waiting, needsAttention);
    }

    private void StartDownloadWorker(NativeDownloadTask state)
    {
        var id = state.Dto.Id;
        _batch.Start(id);
        // Register immediately when there is no scheduled delay, preserving the caller's queue order.
        var slot = WaitForDownloadSlotAsync(state, state.StopSource.Token);
        state.Worker = Task.Run(async () =>
        {
            try { await ProcessDownloadAsync(state, slot); }
            finally
            {
                lock (state.Gate) _batch.Finish(id, state.Dto.Status);
            }
        }, CancellationToken.None);
    }


    /// <summary>判断指定本地漫画是否仍有未结束任务，兼顾重复目录与尚未解析出目录的任务。</summary>
    public bool HasActiveTaskForManga(string rootDirectory)
    {
        var resolvedRoot = _library.ResolveLibraryRoot(rootDirectory);
        var metadata = _library.LoadLibraryMetadata(resolvedRoot);
        var mangaId = JmComicService.ParseMangaId(metadata?.MangaUrl ?? string.Empty).MangaId
            ?? JmComicService.ParseMangaId(Path.GetFileName(resolvedRoot)).MangaId;

        foreach (var state in _downloads.Values)
        {
            var snapshot = CloneTask(state);
            if (IsTerminal(snapshot.Status) && state.Worker?.IsCompleted != false) continue;

            string taskRoot;
            lock (state.Gate)
            {
                taskRoot = state.RootDirectory;
            }

            if (!string.IsNullOrWhiteSpace(taskRoot) && LibraryStorageService.SamePath(taskRoot, resolvedRoot))
            {
                return true;
            }

            var taskMangaId = JmComicService.ParseMangaId(state.Request.Url).MangaId;
            if (mangaId is not null && taskMangaId == mangaId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>存储根目录切换后,把历史归档到旧位置并从新位置重新加载。</summary>
    public void ReloadHistoryForStorageChange()
    {
        lock (_queueLock)
        {
            SaveQueue();
            SaveHistory();
            PrepareStorageStateDirectory();
            lock (_historyLock)
            {
                // 保存时仍绑定旧书库，加载前才切换路径，避免覆盖目标书库已有历史。
                _historyFile = Path.Combine(StateDirectory, "task_history.json");
                _history.Clear();
                _history.AddRange(LoadHistory());
            }
            foreach (var state in _downloads.Values) state.Dispose();
            _downloads.Clear();
            _creationOrder.Clear();
            _batch.Reset();
            _queueFile = Path.Combine(StateDirectory, "task_queue.json");
            RestoreQueue();
        }
    }

    internal T RunWithIdleManga<T>(string rootDirectory, Func<T> action)
    {
        lock (_createLock)
        {
            EnsureNoLibraryMaintenance();
            if (HasActiveTaskForManga(rootDirectory))
                throw new InvalidOperationException("这部漫画仍有未结束的下载任务，请先停止任务再清理。");
            _libraryMaintenance = true;
        }
        try { return action(); }
        finally { lock (_createLock) _libraryMaintenance = false; }
    }

    internal T RunWithIdleLibrary<T>(Func<T> action)
    {
        TryEnterIdleLibrary(skipIfBusy: false);
        try { return action(); }
        finally { lock (_createLock) _libraryMaintenance = false; }
    }

    internal bool TryRunWithIdleLibrary(Action action)
    {
        if (!TryEnterIdleLibrary(skipIfBusy: true)) return false;
        try { action(); return true; }
        finally { lock (_createLock) _libraryMaintenance = false; }
    }

    private bool TryEnterIdleLibrary(bool skipIfBusy)
    {
        lock (_createLock)
        {
            if (_shuttingDown || _libraryMaintenance)
            {
                if (skipIfBusy) return false;
                EnsureNoLibraryMaintenance();
                throw new InvalidOperationException("下载服务正在关闭。");
            }
            if (_downloads.Values.Any(state => state.Worker?.IsCompleted == false))
            {
                if (skipIfBusy) return false;
                throw new InvalidOperationException("请先停止正在执行或等待的下载任务，再备份或恢复数据。");
            }
            _libraryMaintenance = true;
            return true;
        }
    }

    internal IEnumerable<(string Status, string? ErrorCode)> ReadDiagnosticTaskStates()
    {
        foreach (var task in _downloads.Values)
        {
            (string, string?) snapshot;
            lock (task.Gate) snapshot = (task.Dto.Status, task.Dto.TaskError?.Code);
            yield return snapshot;
        }
    }

    private void EnsureNoLibraryMaintenance()
    {
        if (_libraryMaintenance)
            throw new InvalidOperationException("书库正在校验或清理副本，请完成后再启动下载。");
    }

    public void Dispose()
    {
        lock (_queueLock)
        {
            if (_shuttingDown) return;
            SaveQueue();
            _shuttingDown = true;
            _queueTimer?.Dispose();
        }
        if (_applicationSettings is not null)
        {
            _applicationSettings.DownloadPlanChanged -= OnDownloadPlanChanged;
            _applicationSettings.DownloadNotificationChanged -= OnDownloadNotificationChanged;
        }
        // 必须先取消、等 worker 退出,再释放 CTS。直接 Dispose 会在仍在运行的 worker 底下
        // 释放它正在使用的 token,后台线程随即抛 ObjectDisposedException,并留下 .part 残件。
        // 这里用完成回调而不是阻塞等待:Dispose 由窗口关闭触发,不能卡住 UI 线程。
        foreach (var state in _downloads.Values.ToList())
        {
            state.RequestStop();
            var worker = state.Worker;
            if (worker is null || worker.IsCompleted)
            {
                state.Dispose();
                continue;
            }

            worker.ContinueWith(
                _ => state.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    // ---- 任务控制 ----

    public Task<DownloadTaskDto> CreateDownloadAsync(DownloadCreateRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_createLock)
        {
            EnsureNoLibraryMaintenance();
            var duplicate = _downloads.Values.FirstOrDefault(state =>
                !IsTerminal(CloneTask(state).Status) && SameDownloadRequest(state.Request, request));
            if (duplicate is not null)
            {
                return Task.FromResult(CloneTask(duplicate));
            }

            var id = Guid.NewGuid().ToString("N")[..8];
            var state = new NativeDownloadTask(
                new DownloadCreateRequest
                {
                    Url = request.Url,
                    SiteKey = SiteCatalog.Key,
                    Source = request.Source,
                    Chapters = request.Chapters?.ToList(),
                },
                new DownloadTaskDto
                {
                    Id = id,
                    Url = request.Url,
                    SiteKey = SiteCatalog.Key,
                    Status = "pending",
                    StatusText = "等待开始",
                });
            _downloads[id] = state;
            _creationOrder[id] = Interlocked.Increment(ref _creationSequence);
            SaveQueue();
            StartDownloadWorker(state);
            return Task.FromResult(CloneTask(state));
        }
    }

    private static bool SameDownloadRequest(DownloadCreateRequest left, DownloadCreateRequest right)
    {
        var leftId = JmComicService.ParseMangaId(left.Url).MangaId;
        var rightId = JmComicService.ParseMangaId(right.Url).MangaId;
        if (leftId is null || rightId is null || !string.Equals(leftId, rightId, StringComparison.Ordinal)) return false;

        var leftChapters = (left.Chapters ?? []).Select(NormalizeChapterSelection).Order().ToArray();
        var rightChapters = (right.Chapters ?? []).Select(NormalizeChapterSelection).Order().ToArray();
        return leftChapters.SequenceEqual(rightChapters, StringComparer.OrdinalIgnoreCase);
    }

    private static string NormalizeChapterSelection(string value) => value.Trim();

    public Task<DownloadListResponse> GetDownloadsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new DownloadListResponse
        {
            Items = _downloads.Values.Select(CloneTask)
                .OrderByDescending(task => _creationOrder.TryGetValue(task.Id, out var order) ? order : 0)
                .ToList(),
        });
    }

    public Task<DownloadTaskDto> GetDownloadAsync(string taskId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_downloads.TryGetValue(taskId, out var state)) throw new KeyNotFoundException("任务不存在");
        return Task.FromResult(CloneTask(state));
    }

    internal Task<DownloadActionResponse> SetDownloadPriorityAsync(string taskId, bool prioritized,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = RequireTask(taskId);
        lock (state.Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var priority = prioritized ? Interlocked.Increment(ref _queuePrioritySequence) : 0;
            if (state.Dto.Status != "pending" || !_taskGate.TrySetPriority(taskId, priority))
                throw new InvalidOperationException("任务已离开等待队列，无法调整优先顺序。");
            state.Dto.QueuePriority = priority;
        }
        SaveQueue();
        return Task.FromResult(new DownloadActionResponse { Status = CloneTask(state).Status });
    }

    public Task<DownloadActionResponse> PauseDownloadAsync(string taskId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = RequireTask(taskId);
        lock (state.Gate)
        {
            if (state.Dto.Status == "running")
            {
                state.PauseRequested = true;
                state.Dto.Status = "pausing";
                state.Dto.StatusText = "正在暂停，等待当前图片收尾";
            }
        }
        SaveQueue();
        return Task.FromResult(new DownloadActionResponse { Status = CloneTask(state).Status });
    }

    public async Task<DownloadActionResponse> ResumeDownloadAsync(string taskId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = RequireTask(taskId);
        Task? stoppedWorker = null;
        var restarted = false;
        lock (state.Gate)
        {
            if (state.Worker is null && state.Dto.Status is ("paused" or "stopped"))
            {
                stoppedWorker = Task.CompletedTask;
            }
            else if (state.Dto.Status is "paused" or "pausing")
            {
                state.PauseRequested = false;
                state.Dto.Status = "running";
                state.Dto.StatusText = "继续下载中";
                ResetDownloadSpeedLocked(state);
            }
            else if (state.Dto.Status is "stopping" or "stopped")
            {
                stoppedWorker = state.Worker;
            }
        }

        if (stoppedWorker is not null)
        {
            await stoppedWorker.WaitAsync(cancellationToken);
            lock (_createLock)
                lock (state.Gate)
                {
                    if (state.Dto.Status is "stopped" or "paused")
                    {
                        EnsureNoLibraryMaintenance();
                        state.ReplaceStopSource();
                        state.PauseRequested = false;
                        state.HistoryRecorded = false;
                        state.Dto.Status = "running";
                        state.Dto.StatusText = "正在恢复任务，检查本地进度";
                        state.Dto.TaskError = null;
                        ResetDownloadSpeedLocked(state);
                        RemoveHistoryRecord(state.Dto.Id);
                        StartDownloadWorker(state);
                        restarted = true;
                    }
                }
        }
        SaveQueue();
        return new DownloadActionResponse { Status = restarted ? "running" : CloneTask(state).Status };
    }

    public async Task<DownloadActionResponse> RetryDownloadAsync(string taskId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = RequireTask(taskId);
        Task? completedWorker;
        lock (state.Gate)
        {
            if (state.Dto.Status is not ("failed" or "partial"))
            {
                return new DownloadActionResponse { Status = state.Dto.Status };
            }
            completedWorker = state.Worker;
        }

        if (completedWorker is not null)
        {
            await completedWorker.WaitAsync(cancellationToken);
        }

        var restarted = false;
        lock (_createLock)
            lock (state.Gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_downloads.TryGetValue(taskId, out var current) || !ReferenceEquals(current, state))
                    throw new KeyNotFoundException("任务不存在。");
                if (state.Dto.Status is "failed" or "partial")
                {
                    EnsureNoLibraryMaintenance();
                    state.ReplaceStopSource();
                    state.PauseRequested = false;
                    state.HistoryRecorded = false;
                    state.Dto.Status = "running";
                    state.Dto.StatusText = "正在重试失败章节，检查本地进度";
                    state.Dto.TaskError = null;
                    ResetDownloadSpeedLocked(state);
                    RemoveHistoryRecord(state.Dto.Id);
                    AppendLog(state, "info", "手动重试失败章节");
                    StartDownloadWorker(state);
                    restarted = true;
                }
            }

        SaveQueue();
        return new DownloadActionResponse { Status = CloneTask(state).Status, RetryStarted = restarted };
    }

    public Task<DownloadActionResponse> StopDownloadAsync(string taskId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = RequireTask(taskId);
        string responseStatus;
        lock (state.Gate)
        {
            if (state.Dto.Status is "running" or "paused" or "pausing" or "pending" or "scheduled")
            {
                state.PauseRequested = false;
                state.Dto.Status = "stopping";
                state.Dto.StatusText = "正在停止";
                state.Dto.QueuePriority = 0;
                state.StopSource.Cancel();
                if (state.Worker is null)
                {
                    state.Dto.Status = "stopped";
                    state.Dto.StatusText = "已停止";
                }
            }
            responseStatus = state.Dto.Status;
        }
        SaveQueue();
        return Task.FromResult(new DownloadActionResponse { Status = responseStatus });
    }

    public async Task<BatchActionResponse> BatchStopDownloadsAsync(IReadOnlyCollection<string> taskIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new BatchActionResponse();
        foreach (var id in taskIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var response = await StopDownloadAsync(id, cancellationToken);
                if (response.Status is "stopping" or "stopped") result.Stopped.Add(id); else result.Failed.Add(id);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { result.Failed.Add(id); }
        }
        return result;
    }

    public Task<BatchActionResponse> BatchDeleteDownloadsAsync(IReadOnlyCollection<string> taskIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new BatchActionResponse();
        foreach (var id in taskIds)
        {
            if (!_downloads.TryGetValue(id, out var state))
            {
                result.Failed.Add(id);
                continue;
            }
            lock (state.Gate)
            {
                if (IsTerminal(state.Dto.Status) && state.Worker?.IsCompleted != false && _downloads.TryRemove(id, out _))
                {
                    _creationOrder.TryRemove(id, out _);
                    state.Dispose();
                    result.Deleted.Add(id);
                }
                else result.Failed.Add(id);
            }
        }
        SaveQueue();
        return Task.FromResult(result);
    }

    public Task<BatchActionResponse> BatchStopChaptersAsync(
        string taskId,
        IReadOnlyCollection<string> chapterIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = RequireTask(taskId);
        var requested = chapterIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        var result = new BatchActionResponse();
        CancellationTokenSource? activeChapterSource = null;

        lock (state.Gate)
        {
            foreach (var chapter in state.Dto.Chapters.Where(chapter => requested.Contains(chapter.Id)))
            {
                if (chapter.Status is not ("pending" or "running"))
                {
                    result.Failed.Add(chapter.Id);
                    continue;
                }

                state.StoppedChapterIds.Add(chapter.Id);
                chapter.Status = "stopped";
                chapter.Error = string.Empty;
                result.Stopped.Add(chapter.Id);
            }

            if (state.CurrentChapterId is { Length: > 0 } currentId && requested.Contains(currentId))
            {
                activeChapterSource = state.CurrentChapterStopSource;
            }
            RecalculateTaskProgressLocked(state);
        }

        activeChapterSource?.Cancel();
        if (result.Stopped.Count > 0)
        {
            AppendLog(state, "info", $"已请求停止 {result.Stopped.Count} 个章节");
        }
        return Task.FromResult(result);
    }

    // Task-list deletion removes queue records only, never library images or metadata.
    // Restored tasks intentionally have no resolved Manga object; chapter DTOs are sufficient.
    public Task<BatchActionResponse> BatchDeleteChaptersAsync(
        string taskId,
        IReadOnlyCollection<string> chapterIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = RequireTask(taskId);
        var requested = chapterIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        var result = new BatchActionResponse();

        lock (state.Gate)
        {
            // Do not race a worker rebuilding progress or writing chapter metadata.
            if (state.Worker?.IsCompleted == false || !(IsTerminal(state.Dto.Status) || state.Dto.Status == "paused"))
            {
                result.Failed.AddRange(requested);
                return Task.FromResult(result);
            }
            foreach (var id in requested)
            {
                if (state.Dto.Chapters.RemoveAll(chapter => chapter.Id == id) == 0)
                {
                    result.Failed.Add(id);
                    continue;
                }
                state.StoppedChapterIds.Add(id);
                state.DeletedChapterIds.Add(id);
                result.Deleted.Add(id);
            }
            state.TotalChapterCount = state.Dto.Chapters.Count;
            RecalculateTaskProgressLocked(state);
            if (result.Deleted.Count > 0 && state.Dto.Chapters.Count == 0 && _downloads.TryRemove(taskId, out _))
            {
                _creationOrder.TryRemove(taskId, out _);
                state.Dispose();
                result.RemovedTasks.Add(taskId);
            }
            else if (result.Deleted.Count > 0)
            {
                state.Dto.TaskError = null;
                state.Dto.StatusText = $"已移除 {result.Deleted.Count} 个章节记录，保留本地文件";
                AppendLog(state, "info", state.Dto.StatusText);
            }
        }
        SaveQueue();
        return Task.FromResult(result);
    }

    // ---- 下载历史 ----

    public Task<DownloadHistoryResponse> GetDownloadHistoryAsync(int page, int pageSize, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_historyLock)
        {
            var safePage = Math.Max(page, 1);
            var safePageSize = Math.Clamp(pageSize, 1, 100);
            return Task.FromResult(new DownloadHistoryResponse
            {
                Items = _history.AsEnumerable().Reverse().Skip((safePage - 1) * safePageSize).Take(safePageSize).Select(CloneHistory).ToList(),
                Total = _history.Count,
                Page = safePage,
                PageSize = safePageSize,
            });
        }
    }

    public Task ClearDownloadHistoryAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_historyLock) _history.Clear();
        SaveHistory();
        return Task.CompletedTask;
    }

    public Task<int> DeleteDownloadHistoryAsync(
        IReadOnlyCollection<string> historyIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requested = historyIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        if (requested.Count == 0)
        {
            return Task.FromResult(0);
        }

        int removed;
        lock (_historyLock)
        {
            removed = _history.RemoveAll(item => requested.Contains(item.Id));
        }
        if (removed > 0)
        {
            SaveHistory();
        }
        return Task.FromResult(removed);
    }

    // ---- 下载执行 ----

    private async Task ProcessDownloadAsync(NativeDownloadTask state, Task slot)
    {
        var token = state.StopSource.Token;
        var failures = new List<FailedChapterRecord>();
        var slotAcquired = false;
        try
        {
            await slot;
            slotAcquired = true;
            JmMangaInfo? manga;
            lock (state.Gate)
            {
                token.ThrowIfCancellationRequested();
                state.Dto.QueuePriority = 0;
                state.Dto.Status = "running";
                state.Dto.StatusText = "正在检查本地进度";
                manga = state.Manga;
            }
            if (manga is null)
            {
                AppendLog(state, "info", "正在解析漫画链接...");
                manga = await ResolveMangaInfoForRunAsync(null, state.Request.Url, token);
                AppendLog(state, "info", $"漫画: {manga.Title}，共 {manga.Chapters.Count} 章");
            }
            else
            {
                AppendLog(state, "info", "复用已解析的漫画信息，正在检查本地进度...");
            }
            lock (state.Gate)
            {
                state.Manga = manga;
                state.Dto.MangaTitle = manga.Title;
                state.Dto.SiteKey = SiteCatalog.Key;
            }
            var rootDirectory = ResolveMangaRootDirectory(manga);
            Directory.CreateDirectory(rootDirectory);
            var requestedSelection = SelectChapters(manga, state.Request.Chapters)
                .Where(chapter => !state.DeletedChapterIds.Contains(chapter.Id)).ToList();
            if (requestedSelection.Count == 0) throw new InvalidOperationException("没有匹配到可下载章节");

            var localChapters = GetLocalDownloadedChapters(rootDirectory);
            if (requestedSelection.All(chapter => localChapters.ContainsKey(chapter.Order)))
            {
                lock (state.Gate)
                {
                    state.RootDirectory = rootDirectory;
                    state.TotalChapterCount = requestedSelection.Count;
                    state.CompletedChapterCount = requestedSelection.Count;
                    state.Dto.LocalSkippedChapterCount = requestedSelection.Count;
                    state.Dto.RequestedChapterCount = requestedSelection.Count;
                    state.Dto.Chapters = requestedSelection.Select(chapter =>
                    {
                        var downloaded = localChapters[chapter.Order];
                        return new DownloadChapterProgressDto
                        {
                            Id = chapter.Id,
                            Title = chapter.Title,
                            Status = "completed",
                            CompletedImages = downloaded.ImageCount,
                            TotalImages = downloaded.ImageCount,
                            Progress = 100,
                            DirectoryName = downloaded.DirName,
                        };
                    }).ToList();
                    state.Dto.Progress = 100;
                    state.Dto.Status = "completed";
                    state.Dto.StatusText = "本地已下载，已跳过";
                    state.Dto.TaskError = null;
                }
                AppendLog(state, "info", "所选章节本地已完整下载，跳过重复下载");
                return;
            }

            var selected = requestedSelection
                .Where(chapter => !localChapters.ContainsKey(chapter.Order))
                .ToList();
            var skippedLocalCount = requestedSelection.Count - selected.Count;
            lock (state.Gate)
            {
                state.Dto.LocalSkippedChapterCount = skippedLocalCount;
                state.Dto.RequestedChapterCount = requestedSelection.Count;
            }
            if (skippedLocalCount > 0)
            {
                AppendLog(state, "info", $"本地已有 {skippedLocalCount} 章，仅下载缺少的 {selected.Count} 章");
            }

            lock (state.Gate)
            {
                state.RootDirectory = rootDirectory;
                state.TotalChapterCount = selected.Count;
                state.Dto.Status = "running";
                state.Dto.StatusText = $"准备下载 0/{selected.Count} 章";
                state.Dto.Chapters = selected.Select(chapter => new DownloadChapterProgressDto
                {
                    Id = chapter.Id,
                    Title = chapter.Title,
                    Status = state.StoppedChapterIds.Contains(chapter.Id) ? "stopped" : "pending",
                }).ToList();
            }
            AppendLog(state, "info", $"保存目录: {rootDirectory}");
            var concurrency = _applicationSettings?.DownloadConcurrency ?? 3;
            AppendLog(state, "info", $"图片并发: {concurrency}");

            var completed = 0;
            var chapterMaxAttempts = Math.Max(1, _applicationSettings?.ChapterRetryCount ?? 3);
            for (var chapterIndex = 0; chapterIndex < selected.Count; chapterIndex++)
            {
                var chapter = selected[chapterIndex];
                var chapterNumber = chapterIndex + 1;
                token.ThrowIfCancellationRequested();
                await WaitWhilePausedAsync(state, completed, selected.Count, token);
                if (IsChapterStopRequested(state, chapter.Id))
                {
                    AppendLog(state, "info", $"跳过章节: {chapter.Title}");
                    continue;
                }

                using var chapterStopSource = CancellationTokenSource.CreateLinkedTokenSource(token);
                lock (state.Gate)
                {
                    state.CurrentChapterId = chapter.Id;
                    state.CurrentChapterStopSource = chapterStopSource;
                }
                try
                {
                    ResetDownloadSpeed(state);
                    UpdateChapterProgress(state, chapter.Id, "running", 0, 0, string.Empty);
                    SetStatus(state, "running", $"第 {chapterNumber}/{selected.Count} 章 · {chapter.Title} · 准备中");
                    AppendLog(state, "info", $"开始章节: {chapter.Title}");

                    Exception? lastError = null;
                    JmChapterDownloadResult? result = null;
                    for (var attempt = 0; attempt < chapterMaxAttempts; attempt++)
                    {
                        try
                        {
                            result = await _jmComic.DownloadChapterAsync(
                                chapter,
                                rootDirectory,
                                concurrency,
                                chapterStopSource.Token,
                                imageProgress => ReportImageProgress(
                                    state,
                                    chapter,
                                    completed,
                                    selected.Count,
                                    chapterNumber,
                                    imageProgress),
                                waitBeforeImage: imageToken => WaitWhilePausedAsync(
                                    state,
                                    completed,
                                    selected.Count,
                                    imageToken,
                                    logTransitions: false),
                                throttleBytes: (bytes, imageToken) => _bandwidthLimiter.WaitAsync(
                                    bytes,
                                    () => (_applicationSettings?.DownloadSpeedLimitKbps ?? 0) * 1024L,
                                    imageToken),
                                preferredDirectoryName: PreferredChapterDirectoryName(
                                    chapter,
                                    rootDirectory,
                                    manga.Id));
                            break;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (JmChapterUnavailableException ex)
                        {
                            chapterStopSource.Token.ThrowIfCancellationRequested();
                            lastError = ex;
                            AppendLog(state, "warn", $"源站暂无图片，跳过本轮自动重试：{chapter.Title}");
                            break;
                        }
                        catch (Exception ex)
                        {
                            lastError = ex;
                            if (attempt < chapterMaxAttempts - 1)
                            {
                                AppendLog(state, "warn", $"章节失败，准备重试 ({attempt + 1}/{chapterMaxAttempts - 1})：{chapter.Title} - {ex.Message}");
                                await Task.Delay(
                                    TimeSpan.FromSeconds(Math.Min(1.5 * (attempt + 1), 5)),
                                    chapterStopSource.Token);
                            }
                        }
                    }

                    if (result is null)
                    {
                        var failureReason = lastError?.Message ?? "章节下载失败";
                        failures.Add(new FailedChapterRecord
                        {
                            Order = chapter.Order,
                            Slug = chapter.Id,
                            Title = chapter.Title,
                            Reason = failureReason,
                        });
                        MarkChapterFailed(state, chapter.Id, failureReason);
                        AppendLog(state, "error", $"章节失败: {chapter.Title} - {failures[^1].Reason}");
                        continue;
                    }

                    if (IsChapterStopRequested(state, chapter.Id))
                    {
                        UpdateChapterProgress(state, chapter.Id, "stopped", 0, 0, string.Empty);
                        continue;
                    }

                    completed++;
                    lock (state.Gate)
                    {
                        var chapterProgress = state.Dto.Chapters.FirstOrDefault(item => item.Id == chapter.Id);
                        if (chapterProgress is not null)
                        {
                            chapterProgress.Status = "completed";
                            chapterProgress.CompletedImages = result.ImageCount;
                            chapterProgress.TotalImages = result.ImageCount;
                            chapterProgress.Progress = 100;
                            chapterProgress.Error = string.Empty;
                            chapterProgress.DirectoryName = result.DirectoryName;
                        }
                        state.CompletedChapterCount = completed;
                        state.Dto.Progress = completed / (double)selected.Count * 100;
                        state.Dto.Status = "running";
                        state.Dto.StatusText = $"已完成 {completed}/{selected.Count} 章";
                    }
                    AppendLog(state, "progress", $"完成章节: {chapter.Title} ({result.ImageCount} 张图片)");
                    SaveLibraryMetadata(state, false, failures);
                }
                catch (OperationCanceledException) when (
                    !token.IsCancellationRequested &&
                    IsChapterStopRequested(state, chapter.Id))
                {
                    if (!IsChapterDeleteRequested(state, chapter.Id))
                    {
                        UpdateChapterProgress(state, chapter.Id, "stopped", 0, 0, string.Empty);
                        AppendLog(state, "info", $"已停止章节: {chapter.Title}");
                    }
                }
                finally
                {
                    lock (state.Gate)
                    {
                        if (string.Equals(state.CurrentChapterId, chapter.Id, StringComparison.Ordinal))
                        {
                            state.CurrentChapterId = string.Empty;
                            state.CurrentChapterStopSource = null;
                        }
                    }
                }
            }

            int completedCount;
            int stoppedCount;
            int totalCount;
            lock (state.Gate)
            {
                completedCount = state.Dto.Chapters.Count(chapter => chapter.Status == "completed");
                stoppedCount = state.Dto.Chapters.Count(chapter => chapter.Status == "stopped");
                totalCount = state.Dto.Chapters.Count;
                RecalculateTaskProgressLocked(state);
            }

            if (totalCount == 0)
            {
                lock (state.Gate)
                {
                    state.Dto.Status = "stopped";
                    state.Dto.StatusText = "所有章节均已删除";
                    state.Dto.TaskError = null;
                }
                SaveLibraryMetadata(state, false, failures);
            }
            else if (failures.Count > 0 || stoppedCount > 0)
            {
                var status = completedCount > 0 ? "partial" : stoppedCount == totalCount ? "stopped" : "failed";
                var summary = $"完成 {completedCount}/{totalCount} 章";
                lock (state.Gate)
                {
                    state.Dto.Status = status;
                    state.Dto.StatusText = stoppedCount > 0
                        ? $"{summary}，已停止 {stoppedCount} 章"
                        : summary;
                    state.Dto.TaskError = failures.Count > 0
                        ? new ApiError { Code = "download_failed", Message = $"{summary}，失败章节 {failures.Count} 个" }
                        : null;
                }
                SaveLibraryMetadata(state, false, failures);
            }
            else
            {
                lock (state.Gate)
                {
                    state.Dto.Status = "completed";
                    state.Dto.StatusText = $"下载完成 {completedCount}/{totalCount} 章";
                    state.Dto.Progress = 100;
                    state.Dto.TaskError = null;
                }
                AppendLog(state, "info", "下载完成");
                SaveLibraryMetadata(state, true, failures);
            }
        }
        catch (OperationCanceledException)
        {
            lock (state.Gate)
            {
                foreach (var chapter in state.Dto.Chapters.Where(item => item.Status == "running"))
                {
                    chapter.Status = "stopped";
                }
                state.Dto.Status = "stopped";
                state.Dto.StatusText = $"已停止，完成 {state.CompletedChapterCount}/{state.TotalChapterCount} 章";
                state.Dto.TaskError = null;
            }
            AppendLog(state, "info", "下载已停止");
            if (!_shuttingDown && state.Manga is not null) SaveLibraryMetadata(state, false, failures);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "下载任务 {TaskId} 执行失败", state.Dto.Id);
            lock (state.Gate)
            {
                foreach (var chapter in state.Dto.Chapters.Where(item => item.Status == "running"))
                {
                    chapter.Status = "failed";
                    chapter.Error = ex.Message;
                }
                state.Dto.Status = "failed";
                state.Dto.StatusText = "下载失败";
                state.Dto.TaskError = new ApiError { Code = "download_failed", Message = ex.Message };
            }
            AppendLog(state, "error", ex.Message);
        }
        finally
        {
            if (slotAcquired) _taskGate.Release();
            lock (_queueLock)
            {
                if (!_shuttingDown)
                {
                    RecordHistory(state);
                    SaveQueue();
                }
            }
        }
    }

    private async Task WaitForDownloadSlotAsync(NativeDownloadTask state, CancellationToken cancellationToken)
    {
        await WaitForScheduledStartAsync(state, cancellationToken).ConfigureAwait(false);
        Task slot;
        lock (state.Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            state.Dto.Status = "pending";
            state.Dto.StatusText = "等待下载槽位";
            slot = _taskGate.WaitAsync(state.Dto.Id, state.Dto.QueuePriority, cancellationToken);
        }
        await slot.ConfigureAwait(false);
    }

    private Task WaitForScheduledStartAsync(NativeDownloadTask state, CancellationToken cancellationToken) =>
        _scheduleWaiter.WaitAsync(scheduled =>
        {
            lock (state.Gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                state.Dto.Status = "scheduled";
                state.Dto.StatusText = $"计划于 {scheduled:MM-dd HH:mm} 开始";
            }
        }, cancellationToken);

    public async Task<int> RetryAllFailedAsync(CancellationToken cancellationToken = default)
    {
        var ids = _downloads.Values.Select(CloneTask)
            .Where(task => task.Status is "failed" or "partial")
            .Select(task => task.Id).ToList();
        foreach (var id in ids) await RetryDownloadAsync(id, cancellationToken);
        return ids.Count;
    }

    internal Task<JmMangaInfo> ResolveMangaInfoForRunAsync(
        JmMangaInfo? cached,
        string mangaUrl,
        CancellationToken cancellationToken) =>
        cached is not null
            ? Task.FromResult(cached)
            : _jmComic.GetMangaInfoFromUrlAsync(mangaUrl, cancellationToken);

    internal string ResolveMangaRootDirectory(JmMangaInfo manga)
    {
        var candidates = new List<(string Path, bool Completed, int ChapterCount, DateTime SavedAt)>();
        foreach (var directory in new DirectoryInfo(_library.StorageRoot).EnumerateDirectories())
        {
            var metadata = _library.LoadLibraryMetadata(directory.FullName);
            var metadataId = JmComicService.ParseMangaId(metadata?.MangaUrl ?? string.Empty).MangaId
                ?? JmComicService.ParseMangaId(directory.Name).MangaId;
            var titleMatches = string.Equals(metadata?.MangaTitle, manga.Title, StringComparison.OrdinalIgnoreCase);
            if (string.Equals(metadataId, manga.Id, StringComparison.Ordinal) ||
                (metadataId is null && titleMatches))
            {
                candidates.Add((
                    directory.FullName,
                    metadata?.Completed ?? false,
                    _library.EnumerateChapterDirectories(directory.FullName).Count,
                    directory.LastWriteTime));
            }
        }

        if (candidates.Count > 0)
            return candidates
                .OrderByDescending(candidate => candidate.Completed)
                .ThenByDescending(candidate => candidate.ChapterCount)
                .ThenByDescending(candidate => candidate.SavedAt)
                .First().Path;

        var legacy = Path.Combine(_library.StorageRoot, JmComicService.SanitizeFileName(manga.Title));
        if (Directory.Exists(legacy) && _library.LoadLibraryMetadata(legacy) is null) return legacy;

        if (_applicationSettings?.DownloadDirectoryLayout == ApplicationSettingsService.DirectoryLayoutJmCompatible)
        {
            return Path.Combine(_library.StorageRoot, manga.Id);
        }

        return Path.Combine(
            _library.StorageRoot,
            JmComicService.SanitizeFileName($"{manga.Title} [{manga.Id}]"));
    }

    internal static string? PreferredChapterDirectoryName(
        JmChapter chapter,
        string rootDirectory,
        string mangaId) =>
        string.Equals(Path.GetFileName(rootDirectory), mangaId, StringComparison.Ordinal)
            ? chapter.Order.ToString(CultureInfo.InvariantCulture)
            : null;

    internal Dictionary<int, DownloadedChapterRecord> GetLocalDownloadedChapters(string rootDirectory)
    {
        var metadata = _library.LoadLibraryMetadata(rootDirectory);
        return _library.EnumerateChapterDirectories(rootDirectory)
            .Select(directory => (Directory: directory, Images: _library.EnumerateImages(directory.FullName)))
            .Where(item => item.Images.Count > 0 && item.Images.All(path => new FileInfo(path).Length > 0))
            .Select(item => new DownloadedChapterRecord
            {
                Order = LibraryStorageService.ChapterOrder(item.Directory.Name),
                DirName = item.Directory.Name,
                Title = LibraryStorageService.ChapterTitle(item.Directory.Name),
                ImageCount = item.Images.Count,
            })
            .Where(chapter => chapter.Order > 0 && chapter.ImageCount > 0)
            .Where(chapter => !(metadata?.LastFailedChapterRecords.Any(failed => failed.Order == chapter.Order) ?? false) &&
                chapter.ImageCount >= (metadata?.DownloadedChapters.FirstOrDefault(record => record.Order == chapter.Order)?.ImageCount ?? 0))
            .GroupBy(chapter => chapter.Order)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(chapter => chapter.ImageCount).First());
    }

    internal static bool IsAlreadyDownloaded(
        LibraryMetadata? metadata,
        JmMangaInfo manga,
        IReadOnlyCollection<JmChapter> selected)
    {
        if (metadata is null) return false;
        var metadataId = JmComicService.ParseMangaId(metadata.MangaUrl).MangaId;
        if (!string.Equals(metadataId, manga.Id, StringComparison.Ordinal)) return false;
        return selected.All(chapter => metadata.DownloadedChapters.Any(downloaded =>
            downloaded.Order == chapter.Order && downloaded.ImageCount > 0));
    }

    private static void ReportImageProgress(
        NativeDownloadTask state,
        JmChapter chapter,
        int completedChapters,
        int totalChapters,
        int chapterNumber,
        JmImageProgress imageProgress)
    {
        lock (state.Gate)
        {
            var progress = state.Dto.Chapters.FirstOrDefault(item => item.Id == chapter.Id);
            if (progress is null) return;

            UpdateDownloadSpeedLocked(state, imageProgress);
            progress.Status = "running";
            progress.CompletedImages = imageProgress.CompletedImages;
            progress.TotalImages = imageProgress.TotalImages;
            progress.Progress = imageProgress.TotalImages > 0
                ? imageProgress.CompletedImages / (double)imageProgress.TotalImages * 100
                : 0;
            progress.Error = string.Empty;

            var chapterFraction = imageProgress.TotalImages > 0
                ? imageProgress.CompletedImages / (double)imageProgress.TotalImages
                : 0;
            state.Dto.Progress = totalChapters > 0
                ? (completedChapters + chapterFraction) / totalChapters * 100
                : 0;
            state.Dto.Status = "running";
            state.Dto.StatusText = imageProgress.TotalImages > 0
                ? $"第 {chapterNumber}/{totalChapters} 章 · {chapter.Title} · {imageProgress.CompletedImages}/{imageProgress.TotalImages} 页"
                : $"第 {chapterNumber}/{totalChapters} 章 · {chapter.Title} · 准备中";
        }
    }

    private static void ResetDownloadSpeed(NativeDownloadTask state)
    {
        lock (state.Gate)
        {
            ResetDownloadSpeedLocked(state);
        }
    }

    private static void ResetDownloadSpeedLocked(NativeDownloadTask state)
    {
        state.Dto.DownloadSpeedBytesPerSecond = 0;
        state.SpeedLastReportedBytes = 0;
        state.SpeedWindowBytes = 0;
        state.SpeedWindowStartedTimestamp = Stopwatch.GetTimestamp();
        state.SpeedLastCompletedImages = 0;
        state.SpeedLastActivityAt = null;
    }

    private static void UpdateDownloadSpeedLocked(NativeDownloadTask state, JmImageProgress imageProgress)
    {
        var nowTimestamp = Stopwatch.GetTimestamp();
        if (state.SpeedWindowStartedTimestamp == 0 ||
            imageProgress.DownloadedBytes < state.SpeedLastReportedBytes)
        {
            ResetDownloadSpeedLocked(state);
            nowTimestamp = state.SpeedWindowStartedTimestamp;
        }

        if (imageProgress.DownloadedBytes == 0 && state.SpeedLastReportedBytes == 0)
        {
            state.SpeedWindowStartedTimestamp = nowTimestamp;
            state.SpeedLastCompletedImages = imageProgress.CompletedImages;
            return;
        }

        var delta = Math.Max(imageProgress.DownloadedBytes - state.SpeedLastReportedBytes, 0);
        var imageCompleted = imageProgress.CompletedImages > state.SpeedLastCompletedImages;
        state.SpeedLastReportedBytes = imageProgress.DownloadedBytes;
        state.SpeedLastCompletedImages = imageProgress.CompletedImages;
        if (delta > 0)
        {
            state.SpeedWindowBytes += delta;
            state.SpeedLastActivityAt = DateTimeOffset.UtcNow;
        }

        var elapsed = Stopwatch.GetElapsedTime(state.SpeedWindowStartedTimestamp, nowTimestamp);
        if (state.SpeedWindowBytes == 0 ||
            (!imageCompleted && elapsed < TimeSpan.FromMilliseconds(150) && state.SpeedWindowBytes < 256 * 1024))
        {
            return;
        }

        var currentSpeed = state.SpeedWindowBytes / Math.Max(elapsed.TotalSeconds, 0.001);
        state.Dto.DownloadSpeedBytesPerSecond = state.Dto.DownloadSpeedBytesPerSecond <= 0
            ? currentSpeed
            : state.Dto.DownloadSpeedBytesPerSecond * 0.65 + currentSpeed * 0.35;
        state.SpeedWindowBytes = 0;
        state.SpeedWindowStartedTimestamp = nowTimestamp;
    }

    private static void UpdateChapterProgress(
        NativeDownloadTask state,
        string chapterId,
        string status,
        int completedImages,
        int totalImages,
        string error)
    {
        lock (state.Gate)
        {
            var progress = state.Dto.Chapters.FirstOrDefault(item => item.Id == chapterId);
            if (progress is null) return;
            progress.Status = status;
            progress.CompletedImages = completedImages;
            progress.TotalImages = totalImages;
            progress.Progress = totalImages > 0 ? completedImages / (double)totalImages * 100 : 0;
            progress.Error = error;
        }
    }

    private static void MarkChapterFailed(NativeDownloadTask state, string chapterId, string error)
    {
        lock (state.Gate)
        {
            var progress = state.Dto.Chapters.FirstOrDefault(item => item.Id == chapterId);
            if (progress is null) return;
            progress.Status = "failed";
            progress.Error = error;
        }
    }

    private static bool IsChapterStopRequested(NativeDownloadTask state, string chapterId)
    {
        lock (state.Gate)
        {
            return state.StoppedChapterIds.Contains(chapterId);
        }
    }

    private static bool IsChapterDeleteRequested(NativeDownloadTask state, string chapterId)
    {
        lock (state.Gate)
        {
            return state.DeletedChapterIds.Contains(chapterId);
        }
    }

    private static void RecalculateTaskProgressLocked(NativeDownloadTask state)
    {
        state.CompletedChapterCount = state.Dto.Chapters.Count(chapter => chapter.Status == "completed");
        state.TotalChapterCount = state.Dto.Chapters.Count;
        state.Dto.Progress = state.Dto.Chapters.Count == 0
            ? 0
            : state.Dto.Chapters.Sum(chapter => Math.Clamp(chapter.Progress, 0, 100)) / state.Dto.Chapters.Count;
    }

    public static void DeleteChapterDirectories(
        string rootDirectory,
        JmChapter chapter,
        string directoryName)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
        {
            return;
        }

        var root = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var orderPrefix = $"{chapter.Order:000}_";
        var jmDirectoryName = chapter.Order.ToString(CultureInfo.InvariantCulture);
        var candidates = Directory.EnumerateDirectories(root)
            .Where(path =>
            {
                var name = Path.GetFileName(path);
                return (!string.IsNullOrWhiteSpace(directoryName) &&
                        (string.Equals(name, directoryName, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(name, TemporaryChapterPrefix + directoryName, StringComparison.OrdinalIgnoreCase))) ||
                       string.Equals(name, jmDirectoryName, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(name, TemporaryChapterPrefix + jmDirectoryName, StringComparison.OrdinalIgnoreCase) ||
                       name.StartsWith(orderPrefix, StringComparison.OrdinalIgnoreCase) ||
                       name.StartsWith(TemporaryChapterPrefix + orderPrefix, StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        foreach (var candidate in candidates)
        {
            var fullPath = Path.GetFullPath(candidate);
            var parent = Directory.GetParent(fullPath)?.FullName;
            if (!string.Equals(
                    Path.GetFullPath(parent ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    root,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var attributes = File.GetAttributes(fullPath);
            Directory.Delete(fullPath, (attributes & FileAttributes.ReparsePoint) == 0);
        }
    }

    private async Task WaitWhilePausedAsync(
        NativeDownloadTask state,
        int completed,
        int total,
        CancellationToken cancellationToken,
        bool logTransitions = true)
    {
        var logged = false;
        while (true)
        {
            bool paused;
            lock (state.Gate)
            {
                paused = state.PauseRequested;
                if (paused)
                {
                    state.Dto.Status = "paused";
                    state.Dto.StatusText = $"已暂停，完成 {completed}/{total} 章";
                }
            }
            if (!paused) break;
            if (logTransitions && !logged)
            {
                AppendLog(state, "info", "下载已暂停");
                logged = true;
            }
            await Task.Delay(200, cancellationToken);
        }
        if (logTransitions && logged) AppendLog(state, "info", "下载已继续");
    }

    public static List<JmChapter> SelectChapters(JmMangaInfo manga, IReadOnlyCollection<string>? requested)
    {
        if (requested is { Count: > 0 })
        {
            var values = requested.Select(value => value.Trim())
                .Where(value => value.Length > 0)
                .ToHashSet(StringComparer.Ordinal);
            var ids = values.Select(value => JmComicService.ParseMangaId(value).MangaId ?? value)
                .ToHashSet(StringComparer.Ordinal);
            return manga.Chapters.Where(chapter =>
                ids.Contains(chapter.Id) ||
                values.Contains(chapter.Title) ||
                values.Contains($"https://18comic.vip/photo/{chapter.Id}")).ToList();
        }
        if (!string.IsNullOrWhiteSpace(manga.StartChapterId))
        {
            var index = manga.Chapters.FindIndex(chapter => chapter.Id == manga.StartChapterId);
            if (index >= 0) return manga.Chapters.Skip(index).ToList();
        }
        return manga.Chapters.ToList();
    }

    private void SaveLibraryMetadata(NativeDownloadTask state, bool completed, IReadOnlyCollection<FailedChapterRecord> failures)
    {
        if (state.Manga is null || string.IsNullOrWhiteSpace(state.RootDirectory)) return;
        _library.SaveLibraryMetadata(state.Manga, state.Request.Url, state.RootDirectory, completed, failures);
    }

    private List<DownloadHistoryItem> LoadHistory()
    {
        try
        {
            var items = AtomicJsonFile.Read<List<DownloadHistoryItem>>(HistoryFile, JsonOptions) ?? [];
            var changed = false;
            foreach (var item in items)
            {
                changed |= EnrichHistoryMetadata(item);
            }
            var consolidated = ConsolidateHistory(items);
            changed |= consolidated.Count != items.Count;
            if (changed)
            {
                _library.WriteJsonAtomically(HistoryFile, consolidated);
            }
            return consolidated;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取下载历史失败: {Path}", HistoryFile);
            return [];
        }
    }

    private bool EnrichHistoryMetadata(DownloadHistoryItem item)
    {
        var changed = false;
        if (string.IsNullOrWhiteSpace(item.SiteName))
        {
            item.SiteName = SiteCatalog.GetDisplayName(item.SiteKey);
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(item.RootDir) || !Directory.Exists(item.RootDir))
        {
            return changed;
        }

        var metadata = _library.LoadLibraryMetadata(item.RootDir);
        if (item.FailureDetails.Count == 0 && metadata?.LastFailedChapterRecords.Count > 0)
        {
            item.FailureDetails = metadata.LastFailedChapterRecords
                .Select(failure => new DownloadFailureDetail
                {
                    ChapterId = failure.Slug,
                    Title = failure.Title,
                    Reason = failure.Reason,
                })
                .ToList();
            changed = true;
        }
        var localChapterCount = _library.EnumerateChapterDirectories(item.RootDir).Count;
        if (item.DownloadedThisRunChapterCount == 0 && item.Status == "completed" && item.TotalChapterCount > 0)
        {
            item.DownloadedThisRunChapterCount = item.TotalChapterCount;
            changed = true;
        }
        var aggregateTotal = Math.Max(metadata?.TotalChapters ?? 0, item.TotalChapterCount);
        if (localChapterCount > item.CompletedChapterCount)
        {
            item.CompletedChapterCount = localChapterCount;
            changed = true;
        }
        if (aggregateTotal > item.TotalChapterCount)
        {
            item.TotalChapterCount = aggregateTotal;
            changed = true;
        }
        if (item.TotalChapterCount > 0)
        {
            var aggregateProgress = Math.Clamp(item.CompletedChapterCount / (double)item.TotalChapterCount * 100, 0, 100);
            if (Math.Abs(item.Progress - aggregateProgress) > 0.01)
            {
                item.Progress = aggregateProgress;
                changed = true;
            }
            if (item.CompletedChapterCount >= item.TotalChapterCount && item.Status != "completed")
            {
                item.Status = "completed";
                item.TaskError = null;
                changed = true;
            }
        }
        if (string.IsNullOrWhiteSpace(item.MangaTitle) && !string.IsNullOrWhiteSpace(metadata?.MangaTitle))
        {
            item.MangaTitle = metadata.MangaTitle;
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(item.Author) && metadata?.Authors.Count > 0)
        {
            item.Author = string.Join("、", metadata.Authors
                .Where(author => !string.IsNullOrWhiteSpace(author))
                .Distinct(StringComparer.OrdinalIgnoreCase));
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(item.SiteName) && !string.IsNullOrWhiteSpace(metadata?.SiteName))
        {
            item.SiteName = metadata.SiteName;
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(item.Url) && !string.IsNullOrWhiteSpace(metadata?.MangaUrl))
        {
            item.Url = metadata.MangaUrl;
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(item.CoverUrl))
        {
            var chapters = _library.OrderChapterDirectories(_library.EnumerateChapterDirectories(item.RootDir)).ToList();
            item.CoverUrl = metadata?.CoverUrl is { Length: > 0 } coverUrl
                ? coverUrl
                : _library.EnumerateImages(item.RootDir).FirstOrDefault()
                    ?? (chapters.Count > 0 ? _library.EnumerateImages(chapters[0].FullName).FirstOrDefault() : null)
                    ?? string.Empty;
            changed = !string.IsNullOrWhiteSpace(item.CoverUrl) || changed;
        }

        return changed;
    }

    internal static List<DownloadHistoryItem> ConsolidateHistory(IEnumerable<DownloadHistoryItem> items)
    {
        var consolidated = new List<DownloadHistoryItem>();
        foreach (var item in items)
        {
            var key = HistoryMangaKey(item);
            var existingIndex = key.Length == 0
                ? -1
                : consolidated.FindIndex(existing => HistoryMangaKey(existing) == key);
            if (existingIndex >= 0) consolidated.RemoveAt(existingIndex);
            consolidated.Add(item);
        }
        return consolidated;
    }

    private static string HistoryMangaKey(DownloadHistoryItem item)
    {
        var mangaId = JmComicService.ParseMangaId(item.Url).MangaId;
        if (mangaId is not null) return $"{item.SiteKey}:{mangaId}";
        return string.IsNullOrWhiteSpace(item.MangaTitle)
            ? string.Empty
            : $"{item.SiteKey}:title:{item.MangaTitle.Trim().ToUpperInvariant()}";
    }

    private void RecordHistory(NativeDownloadTask state)
    {
        DownloadHistoryItem item;
        lock (state.Gate)
        {
            if (state.HistoryRecorded) return;
            state.HistoryRecorded = true;
            item = new DownloadHistoryItem
            {
                Id = state.Dto.Id,
                Url = state.Dto.Url,
                SiteKey = state.Dto.SiteKey,
                MangaTitle = state.Dto.MangaTitle,
                Author = state.Manga is null
                    ? string.Empty
                    : string.Join("、", state.Manga.Authors
                        .Where(author => !string.IsNullOrWhiteSpace(author))
                        .Distinct(StringComparer.OrdinalIgnoreCase)),
                SiteName = SiteCatalog.DisplayName,
                CoverUrl = state.Manga?.CoverUrl ?? string.Empty,
                Status = state.Dto.Status,
                Progress = state.Dto.Progress,
                CompletedChapterCount = state.CompletedChapterCount,
                TotalChapterCount = state.TotalChapterCount,
                DownloadedThisRunChapterCount = state.CompletedChapterCount,
                RootDir = state.RootDirectory,
                TaskError = state.Dto.TaskError is null ? null : new ApiError { Code = state.Dto.TaskError.Code, Message = state.Dto.TaskError.Message },
                FailureDetails = state.Dto.Chapters
                    .Where(chapter => chapter.Status == "failed")
                    .Select(chapter => new DownloadFailureDetail
                    {
                        ChapterId = chapter.Id,
                        Title = chapter.Title,
                        Reason = chapter.Error,
                    })
                    .ToList(),
                FinishedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            };
        }
        EnrichHistoryMetadata(item);
        lock (_historyLock)
        {
            var key = HistoryMangaKey(item);
            if (key.Length > 0)
            {
                _history.RemoveAll(existing => HistoryMangaKey(existing) == key);
            }
            _history.Add(item);
            if (_history.Count > 200) _history.RemoveRange(0, _history.Count - 200);
        }
        SaveHistory();
    }

    private void RemoveHistoryRecord(string taskId)
    {
        lock (_historyLock)
        {
            _history.RemoveAll(item => string.Equals(item.Id, taskId, StringComparison.Ordinal));
        }
        SaveHistory();
    }

    private void SaveHistory()
    {
        List<DownloadHistoryItem> snapshot;
        lock (_historyLock) snapshot = _history.Select(CloneHistory).ToList();
        _library.WriteJsonAtomically(HistoryFile, snapshot);
    }

    private NativeDownloadTask RequireTask(string id) =>
        _downloads.TryGetValue(id, out var state) ? state : throw new KeyNotFoundException("任务不存在");

    private static void SetStatus(NativeDownloadTask state, string status, string text)
    {
        lock (state.Gate)
        {
            state.Dto.Status = status;
            state.Dto.StatusText = text;
            if (status is "running" or "completed" or "paused" or "pausing" or "stopping" or "stopped") state.Dto.TaskError = null;
        }
    }

    private static void AppendLog(NativeDownloadTask state, string tag, string message)
    {
        lock (state.Gate)
        {
            state.Dto.Logs.Add(new DownloadLogEntry { Time = DateTime.Now.ToString("HH:mm:ss"), Tag = tag, Message = message });
            if (state.Dto.Logs.Count > 200) state.Dto.Logs.RemoveRange(0, state.Dto.Logs.Count - 200);
        }
    }

    private static DownloadTaskDto CloneTask(NativeDownloadTask state)
    {
        lock (state.Gate)
        {
            var speedIsFresh = (state.Dto.Status is "running" or "pausing") &&
                state.SpeedLastActivityAt is { } lastActivity &&
                DateTimeOffset.UtcNow - lastActivity < TimeSpan.FromSeconds(2);
            return new DownloadTaskDto
            {
                Id = state.Dto.Id,
                Url = state.Dto.Url,
                SiteKey = state.Dto.SiteKey,
                MangaTitle = state.Dto.MangaTitle,
                Status = state.Dto.Status,
                StatusText = state.Dto.StatusText,
                QueuePriority = state.Dto.QueuePriority,
                Progress = state.Dto.Progress,
                DownloadSpeedBytesPerSecond = speedIsFresh ? state.Dto.DownloadSpeedBytesPerSecond : 0,
                LocalSkippedChapterCount = state.Dto.LocalSkippedChapterCount,
                RequestedChapterCount = state.Dto.RequestedChapterCount,
                TaskError = state.Dto.TaskError is null ? null : new ApiError { Code = state.Dto.TaskError.Code, Message = state.Dto.TaskError.Message },
                Logs = state.Dto.Logs.Select(log => new DownloadLogEntry { Time = log.Time, Tag = log.Tag, Message = log.Message }).ToList(),
                Chapters = state.Dto.Chapters.Select(chapter => new DownloadChapterProgressDto
                {
                    Id = chapter.Id,
                    Title = chapter.Title,
                    Status = chapter.Status,
                    CompletedImages = chapter.CompletedImages,
                    TotalImages = chapter.TotalImages,
                    Progress = chapter.Progress,
                    Error = chapter.Error,
                    DirectoryName = chapter.DirectoryName,
                }).ToList(),
            };
        }
    }

    private static DownloadHistoryItem CloneHistory(DownloadHistoryItem item) => new()
    {
        Id = item.Id,
        Url = item.Url,
        SiteKey = item.SiteKey,
        MangaTitle = item.MangaTitle,
        Author = item.Author,
        SiteName = item.SiteName,
        CoverUrl = item.CoverUrl,
        Status = item.Status,
        Progress = item.Progress,
        CompletedChapterCount = item.CompletedChapterCount,
        TotalChapterCount = item.TotalChapterCount,
        DownloadedThisRunChapterCount = item.DownloadedThisRunChapterCount,
        RootDir = item.RootDir,
        TaskError = item.TaskError is null ? null : new ApiError { Code = item.TaskError.Code, Message = item.TaskError.Message },
        FailureDetails = item.FailureDetails.Select(detail => new DownloadFailureDetail
        {
            ChapterId = detail.ChapterId,
            Title = detail.Title,
            Reason = detail.Reason,
        }).ToList(),
        FinishedAt = item.FinishedAt,
    };

    private sealed class NativeDownloadTask : IDisposable
    {
        public NativeDownloadTask(DownloadCreateRequest request, DownloadTaskDto dto)
        {
            Request = request;
            Dto = dto;
        }

        public object Gate { get; } = new();
        public DownloadCreateRequest Request { get; }
        public DownloadTaskDto Dto { get; }
        public CancellationTokenSource StopSource { get; private set; } = new();
        public HashSet<string> StoppedChapterIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> DeletedChapterIds { get; } = new(StringComparer.Ordinal);
        public CancellationTokenSource? CurrentChapterStopSource { get; set; }
        public string CurrentChapterId { get; set; } = string.Empty;
        public Task? Worker { get; set; }
        public bool PauseRequested { get; set; }
        public bool HistoryRecorded { get; set; }
        public string RootDirectory { get; set; } = string.Empty;
        public int CompletedChapterCount { get; set; }
        public int TotalChapterCount { get; set; }
        public JmMangaInfo? Manga { get; set; }
        public long SpeedLastReportedBytes { get; set; }
        public long SpeedWindowBytes { get; set; }
        public long SpeedWindowStartedTimestamp { get; set; }
        public int SpeedLastCompletedImages { get; set; }
        public DateTimeOffset? SpeedLastActivityAt { get; set; }

        public void ReplaceStopSource()
        {
            StopSource.Dispose();
            StopSource = new CancellationTokenSource();
        }

        /// <summary>只请求停止,不释放。关闭流程需要先取消、等 worker 退出,再 Dispose。</summary>
        public void RequestStop()
        {
            try
            {
                StopSource.Cancel();
                CurrentChapterStopSource?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 已经释放过,无需再取消。
            }
        }

        public void Dispose()
        {
            RequestStop();
            StopSource.Dispose();
        }
    }
}

/// <summary>设置变化只重排尚在等待定时的任务，不影响已进入下载队列的任务。</summary>
internal sealed class DownloadScheduleWaiter
{
    private readonly object _gate = new();
    private bool _enabled;
    private TimeSpan _time;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Update(bool enabled, TimeSpan time)
    {
        lock (_gate)
        {
            if (_enabled == enabled && _time == time) return;
            _enabled = enabled;
            _time = time;
            var previous = _changed;
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previous.TrySetResult();
        }
    }

    public async Task WaitAsync(Action<DateTimeOffset> reportSchedule, CancellationToken cancellationToken)
    {
        Task? observedChange = null;
        DateTimeOffset scheduled = default;
        while (true)
        {
            Task changed;
            var scheduleChanged = false;
            var now = DateTimeOffset.Now;
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_enabled) return;
                changed = _changed.Task;
                if (observedChange != changed)
                {
                    // 只有定时设置改变才计算下一次时间，限速/并发更新不能把任务推迟到明天。
                    var local = now.LocalDateTime.Date + _time;
                    if (local <= now.LocalDateTime) local = local.AddDays(1);
                    scheduled = new DateTimeOffset(local);
                    observedChange = changed;
                    scheduleChanged = true;
                }
            }
            if (scheduleChanged) reportSchedule(scheduled);
            var delay = scheduled - DateTimeOffset.Now;
            if (delay <= TimeSpan.Zero) return;
            try { await changed.WaitAsync(delay, cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { /* 重新检查截止时间和同时发生的设置变更。 */ }
        }
    }
}

internal sealed class DownloadBandwidthLimiter
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _nextAvailable = DateTimeOffset.UtcNow;

    public async Task WaitAsync(int bytes, Func<long> bytesPerSecondProvider, CancellationToken cancellationToken)
    {
        var limit = bytesPerSecondProvider();
        if (limit <= 0 || bytes <= 0) return;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (_nextAvailable < now) _nextAvailable = now;
            var delayUntil = _nextAvailable;
            _nextAvailable += TimeSpan.FromSeconds(bytes / (double)limit);
            var delay = delayUntil - now;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken);
        }
        finally { _gate.Release(); }
    }
}
