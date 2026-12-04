namespace Comic.WinUI.Services.Native;

internal sealed class DynamicDownloadTaskGate(Func<int> limitProvider)
{
    private readonly object _gate = new();
    private readonly List<Waiter> _waiting = [];
    private int _active;
    private bool _admissionsPaused;

    public async Task WaitAsync(string taskId, long priority, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var waiter = new Waiter(taskId, priority);
        lock (_gate)
        {
            _waiting.Add(waiter);
            AdmitWaitingTasks();
        }

        using var registration = cancellationToken.Register(() =>
        {
            lock (_gate)
            {
                if (_waiting.Remove(waiter)) waiter.Ready.TrySetCanceled(cancellationToken);
            }
        });
        await waiter.Ready.Task.ConfigureAwait(false);
    }

    public bool TrySetPriority(string taskId, long priority)
    {
        lock (_gate)
        {
            var waiter = _waiting.Find(item => item.TaskId == taskId);
            if (waiter is null) return false;
            waiter.Priority = priority;
            return true;
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            _active--;
            AdmitWaitingTasks();
        }
    }

    public void NotifyLimitChanged()
    {
        lock (_gate) AdmitWaitingTasks();
    }

    public void SetAdmissionsPaused(bool paused)
    {
        lock (_gate)
        {
            _admissionsPaused = paused;
            AdmitWaitingTasks();
        }
    }

    private void AdmitWaitingTasks()
    {
        if (_admissionsPaused) return;
        var limit = Math.Max(1, limitProvider());
        while (_active < limit && _waiting.Count > 0)
        {
            // Select the earliest waiting task among those with the highest priority.
            var next = _waiting[0];
            foreach (var waiter in _waiting)
            {
                if (waiter.Priority > next.Priority) next = waiter;
            }

            _waiting.Remove(next);
            _active++;
            next.Ready.TrySetResult();
        }
    }

    private sealed class Waiter(string taskId, long priority)
    {
        public string TaskId { get; } = taskId;
        public long Priority { get; set; } = priority;
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
