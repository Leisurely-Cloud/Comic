using System.Collections.ObjectModel;
using Comic.WinUI.Models;
using Comic.WinUI.Services.Native;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Comic.WinUI.ViewModels;

public partial class DownloadPageViewModel
{
    private readonly ObservableCollection<DownloadTaskItemViewModel> _visibleTasks = [];
    private HashSet<string>? _notificationTaskIds;
    private bool _applyingTaskList;

    [ObservableProperty] public partial string TaskSearchText { get; set; } = string.Empty;
    [ObservableProperty] public partial int TaskStatusFilterIndex { get; set; }

    public bool IsShowingNotificationBatch => _notificationTaskIds is not null;
    public bool HasTaskFilters => TaskStatusFilterIndex > 0 || !string.IsNullOrWhiteSpace(TaskSearchText);
    public ObservableCollection<DownloadTaskItemViewModel> VisibleTasks => _visibleTasks;
    public string VisibleTaskCountSummary => HasTaskFilters || IsShowingNotificationBatch
        ? $"显示 {VisibleTasks.Count} / {Tasks.Count} 个任务"
        : TaskCountSummary;

    public string NoVisibleTasksText => VisibleTasks.Count > 0
        ? "请选择一个任务查看详情。"
        : HasTaskFilters || IsShowingNotificationBatch
            ? "当前筛选没有匹配的任务。"
            : "暂无下载任务，可到“找漫画”创建任务。";

    public string NotificationBatchSummary
    {
        get
        {
            var count = Tasks.Count(task => _notificationTaskIds?.Contains(task.Id) == true);
            return count > 0 ? $"本批需处理的任务 · {count} 项" : "本批任务已不在当前列表中";
        }
    }

    private IEnumerable<DownloadTaskItemViewModel> VisibleFailedTasks =>
        VisibleTasks.Where(task => task.Status is "failed" or "partial");

    public bool CanRetryVisibleFailedTasks => !IsBusy && VisibleFailedTasks.Any();
    public bool CanModifySelectedTasks => !IsBusy && HasSelectedTasks;

    partial void OnTaskSearchTextChanged(string value) => RefreshVisibleTasks();
    partial void OnTaskStatusFilterIndexChanged(int value) => RefreshVisibleTasks();

    [RelayCommand]
    private void ClearTaskFilters()
    {
        TaskSearchText = string.Empty;
        TaskStatusFilterIndex = 0;
    }

    internal void SetNotificationBatch(IReadOnlyList<string>? taskIds)
    {
        if (IsBatchMode) ToggleBatchMode();
        else DeselectAllTasks();
        _notificationTaskIds = taskIds is { Count: > 0 } ? taskIds.ToHashSet(StringComparer.Ordinal) : null;
        ClearTaskFilters();
        OnPropertyChanged(nameof(IsShowingNotificationBatch));
        RefreshVisibleTasks();
    }

    private void RefreshVisibleTasks()
    {
        if (_applyingTaskList) return;
        var keyword = TaskSearchText?.Trim() ?? string.Empty;
        var idSearch = keyword.StartsWith("JM", StringComparison.OrdinalIgnoreCase) ? keyword[2..].Trim() : keyword;
        var searchById = idSearch.Length > 0 && idSearch.All(char.IsAsciiDigit);
        var available = Tasks.Where(task =>
            (_notificationTaskIds is null || _notificationTaskIds.Contains(task.Id)) &&
            MatchesTaskStatus(task.Status) &&
            (keyword.Length == 0 || task.MangaTitle?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true ||
             searchById && JmComicService.ParseMangaId(task.Url).MangaId?.Contains(idSearch, StringComparison.Ordinal) == true))
            .ToArray();
        var previous = CurrentTask;
        if (!_visibleTasks.SequenceEqual(available))
        {
            var visible = available.ToHashSet();
            for (var i = _visibleTasks.Count - 1; i >= 0; i--)
            {
                var task = _visibleTasks[i];
                if (visible.Contains(task)) continue;
                _visibleTasks.RemoveAt(i);
                ClearTaskSelection(task);
            }

            for (var i = 0; i < available.Length; i++)
            {
                var task = available[i];
                if (i < _visibleTasks.Count && ReferenceEquals(_visibleTasks[i], task)) continue;
                var oldIndex = _visibleTasks.IndexOf(task);
                if (oldIndex < 0) _visibleTasks.Insert(i, task);
                else _visibleTasks.Move(oldIndex, i);
            }
        }

        CurrentTask = previous is not null && _visibleTasks.Contains(previous) ? previous : SelectPreferredTask();
        OnPropertyChanged(nameof(HasTaskFilters));
        OnPropertyChanged(nameof(VisibleTaskCountSummary));
        OnPropertyChanged(nameof(NoVisibleTasksText));
        OnPropertyChanged(nameof(NotificationBatchSummary));
        NotifyBatchSelectionChanged();
        RetryVisibleFailedTasksCommand.NotifyCanExecuteChanged();
    }

    private bool MatchesTaskStatus(string status) => TaskStatusFilterIndex switch
    {
        1 => status is "pending" or "scheduled" or "running" or "dispatched",
        2 => status is "failed" or "partial" or "failed_to_dispatch",
        3 => status is "paused" or "pausing",
        4 => status == "completed",
        5 => status is "stopped" or "stopping",
        _ => true,
    };

    private static void ClearTaskSelection(DownloadTaskItemViewModel task)
    {
        task.IsSelected = false;
        foreach (var chapter in task.Chapters) chapter.IsSelected = false;
    }

    private void ApplyTaskList(IReadOnlyList<DownloadTaskDto> items)
    {
        var allowed = items.Where(item => !_removedTaskIds.Contains(item.Id)).ToArray();
        var knownIds = allowed.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var existing = Tasks.ToDictionary(item => item.Id, StringComparer.Ordinal);

        _applyingTaskList = true;
        try
        {
            for (var i = Tasks.Count - 1; i >= 0; i--)
            {
                var task = Tasks[i];
                if (knownIds.Contains(task.Id)) continue;
                task.PropertyChanged -= OnTaskSelectionPropertyChanged;
                Tasks.RemoveAt(i);
            }
            for (var i = 0; i < allowed.Length; i++)
            {
                var dto = allowed[i];
                if (existing.TryGetValue(dto.Id, out var task))
                {
                    task.UpdateFrom(dto);
                    if (!ReferenceEquals(Tasks[i], task)) Tasks.Move(Tasks.IndexOf(task), i);
                }
                else
                {
                    task = DownloadTaskItemViewModel.FromDto(dto);
                    task.IsBatchMode = IsBatchMode;
                    AttachTaskSelectionHandlers(task);
                    Tasks.Insert(i, task);
                }
            }
        }
        finally { _applyingTaskList = false; }

        RefreshVisibleTasks();
        NotifyTaskControlCanExecuteChanged();
        OnPropertyChanged(nameof(TaskCountSummary));
    }
}
