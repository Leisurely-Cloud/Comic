using System.Text.Json;
using Comic.WinUI.Models;
using Comic.WinUI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Comic.WinUI.ViewModels;

public partial class LibraryPageViewModel
{
    private CancellationTokenSource? _exportCts;
    private string _exportTaskId = string.Empty;
    private bool _isBatchExport;

    [ObservableProperty]
    public partial bool IsExportCancelling { get; set; }

    [RelayCommand]
    public Task ExportCbz(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(SelectedItem?.RootDir))
        {
            PageError = "请先选择一部漫画。";
            return Task.CompletedTask;
        }

        var root = SelectedItem.RootDir;
        return RunCbzExportAsync(token => _backendClient.ExportCbzAsync(root, token), batch: false, cancellationToken);
    }

    internal Task ExportMarkedCbzAsync(IReadOnlyList<string> roots, string destination, CancellationToken cancellationToken = default) =>
        RunCbzExportAsync(token => _backendClient.ExportBatchCbzAsync(roots, destination, token), batch: true, cancellationToken);

    private async Task RunCbzExportAsync(
        Func<CancellationToken, Task<ExportCbzResponse>> start, bool batch, CancellationToken cancellationToken)
    {
        if (IsExporting) return;

        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _exportCts = source;
        _isBatchExport = batch;
        _exportTaskId = string.Empty;
        var token = source.Token;

        IsExporting = true;
        IsExportCancelling = false;
        ShowExportResult = true;
        ExportStatusTitle = batch ? "整本 CBZ 批量导出" : "CBZ 导出中";
        ExportStatusText = "正在准备导出…";
        ExportOutputDirectory = string.Empty;
        ExportProgress = 0;
        PageError = string.Empty;

        try
        {
            var response = await start(token);
            if (string.IsNullOrEmpty(response.TaskId))
                throw new InvalidOperationException("导出任务创建失败。");

            _exportTaskId = response.TaskId;
            if (IsExportCancelling) await RequestServerExportCancelAsync();
            await foreach (var stateEvent in _eventStream.SubscribeExportAsync(response.TaskId, token))
            {
                if (stateEvent.JsonPayload is null) continue;
                var progress = JsonSerializer.Deserialize<ExportCbzProgress>(stateEvent.JsonPayload);
                if (progress is null) continue;

                if (!string.IsNullOrWhiteSpace(progress.ExportDir)) ExportOutputDirectory = progress.ExportDir;
                if (batch) ShowBatchExportProgress(progress);
                else ShowChapterExportProgress(progress);

                if (progress.Status is "completed" or "failed" or "cancelled") break;
            }
        }
        catch (OperationCanceledException)
        {
            await RequestServerExportCancelAsync();
            ExportStatusTitle = "CBZ 导出已取消";
            ExportStatusText = "导出已取消。";
        }
        catch (Exception ex)
        {
            await RequestServerExportCancelAsync();
            ShowExportFailure(ex is BackendApiException api ? api.Error.Message : ex.Message);
        }
        finally
        {
            _exportTaskId = string.Empty;
            _exportCts = null;
            _isBatchExport = false;
            IsExportCancelling = false;
            IsExporting = false;
        }
    }

    private void ShowChapterExportProgress(ExportCbzProgress progress)
    {
        ExportProgress = progress.TotalChapters > 0
            ? 100d * progress.CurrentIndex / progress.TotalChapters : 0;

        switch (progress.Status)
        {
            case "completed":
                ExportStatusTitle = "CBZ 导出完成";
                ExportStatusText = progress.SkippedChapters.Count > 0
                    ? $"已生成 {progress.ExportedCount} 个文件，跳过 {progress.SkippedChapters.Count} 个空章节。"
                    : $"已生成 {progress.ExportedCount} 个 CBZ 文件。";
                ExportProgress = 100;
                break;
            case "cancelled":
                ExportStatusTitle = "CBZ 导出已取消";
                ExportStatusText = progress.ExportedCount > 0
                    ? $"已保留 {progress.ExportedCount} 个 CBZ 文件。"
                    : "导出已取消。";
                break;
            case "failed":
                ShowExportFailure(progress.Error);
                break;
            case "running" when !IsExportCancelling && progress.TotalChapters > 0:
                ExportStatusText = $"正在导出 {progress.CurrentIndex}/{progress.TotalChapters} 章 · {progress.CurrentChapter}";
                break;
        }
    }

    private void ShowBatchExportProgress(ExportCbzProgress progress)
    {
        var fraction = progress.TotalPages > 0 ? (double)progress.CurrentPage / progress.TotalPages : 0;
        ExportProgress = progress.TotalBooks > 0
            ? Math.Clamp(100d * (progress.ProcessedBooks + fraction) / progress.TotalBooks, 0, 100)
            : 0;

        switch (progress.Status)
        {
            case "failed":
                ShowExportFailure(progress.Error);
                break;
            case "completed":
            case "cancelled":
                var failedCount = progress.FailedBooks.Count;
                ExportStatusTitle = progress.Status == "cancelled" ? "CBZ 批量导出已取消"
                    : progress.ExportedCount == 0 && progress.SkippedExistingCount == 0 && failedCount > 0
                        ? "CBZ 批量导出失败"
                        : "CBZ 批量导出完成";
                var pieces = new List<string> { $"已生成 {progress.ExportedCount} 个 CBZ" };
                if (progress.SkippedExistingCount > 0) pieces.Add($"跳过 {progress.SkippedExistingCount} 个同名文件");
                if (failedCount > 0)
                {
                    pieces.Add($"{failedCount} 部失败");
                    PageError = string.Join("；", progress.FailedBooks.Take(3)
                        .Select(book => $"《{book.Title}》{book.Message}"))
                        + (failedCount > 3 ? $" 等 {failedCount} 部。" : string.Empty);
                }
                ExportStatusText = string.Join("，", pieces) + "。";
                break;
            case "running" when !IsExportCancelling && progress.MangaTitle.Length > 0:
                var index = Math.Min(progress.ProcessedBooks + 1, progress.TotalBooks);
                var pages = progress.TotalPages > 0 ? $" · {progress.CurrentPage}/{progress.TotalPages} 页" : string.Empty;
                ExportStatusText = $"第 {index}/{progress.TotalBooks} 部 · {progress.MangaTitle}{pages}";
                break;
        }
    }

    private void ShowExportFailure(string? error)
    {
        ExportStatusTitle = "CBZ 导出失败";
        ExportStatusText = string.IsNullOrWhiteSpace(error) ? "导出未完成。" : error;
        PageError = ExportStatusText;
    }

    [RelayCommand]
    private async Task CancelExport()
    {
        if (!IsExporting || IsExportCancelling) return;
        IsExportCancelling = true;
        ExportStatusText = "正在取消导出…";
        await RequestServerExportCancelAsync();
    }

    internal void CancelBatchExportWhenLeaving()
    {
        if (_isBatchExport) _exportCts?.Cancel();
    }

    private async Task RequestServerExportCancelAsync()
    {
        if (string.IsNullOrEmpty(_exportTaskId)) return;
        var taskId = _exportTaskId;
        _exportTaskId = string.Empty;
        try { await _backendClient.CancelExportAsync(taskId, CancellationToken.None); }
        catch (Exception) { /* 错误状态由导出订阅报告。 */ }
    }
}
