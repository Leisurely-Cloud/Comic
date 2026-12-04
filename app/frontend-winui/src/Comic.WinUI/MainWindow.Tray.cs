using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Comic.WinUI.Services;
using Comic.WinUI.Services.Native;
using Comic.WinUI.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;

namespace Comic.WinUI;

public sealed partial class MainWindow
{
    private const uint WmSystemCommand = 0x0112;
    private const uint SystemMinimize = 0xF020;
    private const int HideWindow = 0;
    private const int ShowHiddenWindow = 5;
    private const int RestoreWindow = 9;
    private const uint TrayCallback = 0x8069;
    private static readonly TimeSpan NotificationTimeout = TimeSpan.FromMinutes(2);

    private WindowsTrayIcon? _tray;
    private Timer? _trayTimer;
    private DownloadSchedulerService? _downloadScheduler;
    private readonly Queue<DownloadBatchResult> _pendingBatches = new();
    private DownloadBatchResult? _shownBatch;
    private long _shownAt;
    private bool _hiddenInTray;
    private bool _trayRegistrationFailed;
    private uint _taskbarCreated;
    private bool _openTasksWhenReady;
    private IReadOnlyList<string>? _pendingBatchTaskIds;

    private void InitializeTray()
    {
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _tray = new WindowsTrayIcon(_windowHandle, TrayCallback,
            Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        var dispatcher = DispatcherQueue;
        var interval = TimeSpan.FromSeconds(1);
        _trayTimer = new Timer(_ => dispatcher.TryEnqueue(RefreshTray), null, interval, interval);
    }

    private void RefreshTray()
    {
        if (_tray is not { } tray) return;
        var settings = _applicationSettings;
        // The scheduler is normally initialized by the shell. Tray settings also need
        // the queue when the user never visits the download workspace.
        if (_downloadScheduler is null && (settings.MinimizeToTray || settings.NotifyDownloadBatches))
        {
            _downloadScheduler = ((App)Application.Current).Services.GetRequiredService<DownloadSchedulerService>();
        }

        if (!settings.NotifyDownloadBatches)
        {
            _pendingBatches.Clear();
            _shownBatch = null;
        }
        else if (_shownBatch is not null && TimeProvider.System.GetElapsedTime(_shownAt) >= NotificationTimeout)
        {
            _shownBatch = null;
        }

        var ready = _downloadScheduler?.TakeReadyDownloadBatch();
        if (settings.NotifyDownloadBatches && ready is not null) _pendingBatches.Enqueue(ready);
        if (_hiddenInTray && !settings.MinimizeToTray)
            RestoreFromTray(openTasks: false);

        if (!settings.MinimizeToTray && _shownBatch is null && _pendingBatches.Count == 0)
        {
            tray.Remove();
            return;
        }

        var status = _downloadScheduler?.GetTrayDownloadStatus();
        var tooltip = status is { } value ? $"漫画下载器 · {value.Summary}" : "漫画下载器";
        if (!EnsureTrayIcon(tray, tooltip))
        {
            if (_hiddenInTray) RestoreFromTray(openTasks: false);
            return;
        }

        if (settings.MinimizeToTray && !_hiddenInTray && IsIconic(_windowHandle)) HideInTray();

        if (_shownBatch is null && _pendingBatches.TryPeek(out var next) &&
            tray.Notify("漫画下载任务已结束", next.Summary))
        {
            _shownBatch = _pendingBatches.Dequeue();
            _shownAt = TimeProvider.System.GetTimestamp();
            ((App)Application.Current).Services.GetService<ILogger<MainWindow>>()?
                .LogInformation("Windows 已接受批次完成通知。{Summary}", _shownBatch.Summary);
        }
    }

    private bool HandleTrayMessage(uint message, UIntPtr wParam, IntPtr lParam)
    {
        if (_tray is not { } tray) return false;
        if (_taskbarCreated != 0 && message == _taskbarCreated)
        {
            tray.OnExplorerRestarted();
            _shownBatch = null;
            RefreshTray();
        }
        else if (message == WmSystemCommand && (wParam.ToUInt64() & 0xfff0) == SystemMinimize &&
                 _applicationSettings.MinimizeToTray)
        {
            var status = _downloadScheduler?.GetTrayDownloadStatus();
            var tooltip = status is { } value ? $"漫画下载器 · {value.Summary}" : "漫画下载器";
            if (!EnsureTrayIcon(tray, tooltip)) return false;
            HideInTray();
            return true;
        }
        else if (message == TrayCallback)
        {
            var action = (uint)lParam.ToInt64() & 0xffff;
            switch (action)
            {
                case WindowsTrayIcon.Select:
                case WindowsTrayIcon.KeySelect:
                    RestoreFromTray(openTasks: true);
                    break;
                case WindowsTrayIcon.ContextMenu:
                    ShowTrayMenu();
                    break;
                case WindowsTrayIcon.BalloonClicked:
                    if (_applicationSettings.NotifyDownloadBatches && _shownBatch is { } batch)
                        RestoreFromTray(openTasks: true, batch.AttentionTaskIds);
                    _shownBatch = null;
                    break;
                case WindowsTrayIcon.BalloonHidden:
                case WindowsTrayIcon.BalloonTimedOut:
                    _shownBatch = null;
                    break;
            }
            return true;
        }

        return false;
    }

    private bool EnsureTrayIcon(WindowsTrayIcon tray, string tooltip)
    {
        var available = tray.EnsureCreated(tooltip);
        if (!available && !_trayRegistrationFailed)
            ((App)Application.Current).Services.GetService<ILogger<MainWindow>>()?
                .LogWarning("Windows 任务栏未接受漫画下载器的托盘图标。");
        _trayRegistrationFailed = !available;
        return available;
    }

    private void HideInTray()
    {
        _hiddenInTray = true;
        ShowWindow(_windowHandle, HideWindow);
    }

    private async void ShowTrayMenu()
    {
        if (_tray is not { } tray || _downloadScheduler is not { } scheduler) return;
        var status = scheduler.GetTrayDownloadStatus();
        try
        {
            switch (tray.ShowMenu(status.Summary, status.Running > 0))
            {
                case 1:
                    RestoreFromTray(openTasks: true);
                    break;
                case 2:
                    var tasks = await scheduler.GetDownloadsAsync();
                    foreach (var task in tasks.Items.Where(task => task.Status == "running"))
                        await scheduler.PauseDownloadAsync(task.Id);
                    RefreshTray();
                    break;
                case 3:
                    var root = ((App)Application.Current).Services.GetRequiredService<LibraryStorageService>().StorageRoot;
                    if (Directory.Exists(root))
                        Process.Start(new ProcessStartInfo { FileName = root, UseShellExecute = true });
                    break;
                case 4:
                    Close();
                    break;
            }
        }
        catch (Exception ex)
        {
            ((App)Application.Current).Services.GetService<ILogger<MainWindow>>()?
                .LogWarning(ex, "执行托盘操作失败");
        }
    }

    private void ShowMainWindow()
    {
        _hiddenInTray = false;
        ShowWindow(_windowHandle, IsIconic(_windowHandle) ? RestoreWindow : ShowHiddenWindow);
        Activate();
        WindowsTrayIcon.SetForegroundWindow(_windowHandle);
    }

    private void RestoreFromTray(bool openTasks, IReadOnlyList<string>? batchTaskIds = null)
    {
        ShowMainWindow();
        if (!openTasks) return;
        if (!_quickSetupOpen && MainFrame.Content is ShellPage shell)
        {
            shell.OpenDownloadBatch(batchTaskIds);
        }
        else
        {
            _openTasksWhenReady = true;
            _pendingBatchTaskIds = batchTaskIds;
        }
    }

    private void OpenPendingTrayTasks()
    {
        if (_windowClosed || !_openTasksWhenReady || MainFrame.Content is not ShellPage shell) return;
        _openTasksWhenReady = false;
        var batchTaskIds = _pendingBatchTaskIds;
        _pendingBatchTaskIds = null;
        shell.OpenDownloadBatch(batchTaskIds);
    }

    private void DisposeTray()
    {
        _trayTimer?.Dispose();
        _trayTimer = null;
        _tray?.Dispose();
        _tray = null;
    }

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);
}
