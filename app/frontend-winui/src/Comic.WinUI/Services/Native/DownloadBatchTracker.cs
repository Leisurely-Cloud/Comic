namespace Comic.WinUI.Services.Native;

internal sealed class DownloadBatchTracker(TimeProvider time)
{
    internal static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly HashSet<string> _active = [];
    private readonly Dictionary<string, string> _finished = [];
    private long _lastActivity;

    public void Start(string id)
    {
        lock (_gate)
        {
            _active.Add(id);
            _finished.Remove(id);
            _lastActivity = time.GetTimestamp();
        }
    }

    public void Finish(string id, string status)
    {
        lock (_gate)
        {
            if (!_active.Remove(id)) return;
            if (DownloadSchedulerService.IsTerminal(status)) _finished[id] = status;
            _lastActivity = time.GetTimestamp();
        }
    }

    public DownloadBatchResult? TakeReady()
    {
        lock (_gate)
        {
            if (_active.Count > 0 || _finished.Count == 0 || time.GetElapsedTime(_lastActivity) < QuietPeriod)
                return null;

            var completed = _finished.Count(task => task.Value == "completed");
            var stopped = _finished.Count(task => task.Value == "stopped");
            var failures = _finished.Where(task => task.Value is "failed" or "partial").Select(task => task.Key).ToArray();
            _finished.Clear();
            return completed + failures.Length > 0 ? new(completed, failures.Length, stopped, failures) : null;
        }
    }

    public void ClearFinished()
    {
        lock (_gate) _finished.Clear();
    }

    public void Reset()
    {
        lock (_gate)
        {
            _active.Clear();
            _finished.Clear();
        }
    }
}

internal sealed record DownloadBatchResult(int Completed, int NeedsAttention, int Stopped, IReadOnlyList<string> AttentionTaskIds)
{
    public string Summary => $"完成 {Completed} 项 · 需处理 {NeedsAttention} 项"
        + (Stopped > 0 ? $" · 已停止 {Stopped} 项" : string.Empty);
}

internal readonly record struct TrayDownloadStatus(int Running, int Waiting, int NeedsAttention)
{
    public string Summary => $"下载中 {Running} · 等待 {Waiting} · 需处理 {NeedsAttention}";
}
