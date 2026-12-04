using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Comic.WinUI.Services;

public sealed partial class DataMaintenanceService
{
    internal const int AutomaticBackupRetention = 7;
    private static readonly TimeSpan AutomaticBackupInterval = TimeSpan.FromMinutes(1);
    private readonly ApplicationSettingsService _settings;
    private readonly ILogger<DataMaintenanceService>? _logger;
    private readonly object _backupTimerLock = new();
    private Timer? _backupTimer;
    private CancellationTokenSource? _backupRun;
    private bool _disposed;

    internal string AutomaticBackupDirectory =>
        GetAutomaticBackupDirectory(_library.StorageRoot);

    internal void StartAutomaticBackups()
    {
        lock (_backupTimerLock)
        {
            if (_disposed || _backupTimer is not null) return;
            _backupTimer = new Timer(_ => RunAutomaticBackup());
            _settings.AutomaticBackupChanged += OnAutomaticBackupChanged;
            OnAutomaticBackupChanged(null, EventArgs.Empty);
        }
    }

    private void OnAutomaticBackupChanged(object? sender, EventArgs args)
    {
        lock (_backupTimerLock)
        {
            if (_disposed) return;
            if (_settings.AutomaticBackupsEnabled)
                _backupTimer?.Change(TimeSpan.Zero, AutomaticBackupInterval);
            else
            {
                _backupTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _backupRun?.Cancel();
            }
        }
    }

    private void RunAutomaticBackup()
    {
        CancellationTokenSource run;
        lock (_backupTimerLock)
        {
            if (_disposed || _backupRun is not null || !_settings.AutomaticBackupsEnabled) return;
            _backupRun = run = new CancellationTokenSource();
        }
        try { TryCreateAutomaticBackup(DateOnly.FromDateTime(DateTime.Today), run.Token); }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (Exception ex) { _logger?.LogWarning(ex, "自动备份失败"); }
        finally
        {
            lock (_backupTimerLock)
            {
                _backupRun = null;
                run.Dispose();
            }
        }
    }

    internal bool TryCreateAutomaticBackup(DateOnly day, CancellationToken token = default)
    {
        var fileName = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".zip";
        if (!_settings.AutomaticBackupsEnabled || HasPendingRestore ||
            File.Exists(Path.Combine(AutomaticBackupDirectory, fileName)))
            return false;

        var created = false;
        _downloads.TryRunWithIdleLibrary(() =>
        {
            token.ThrowIfCancellationRequested();
            if (HasPendingRestore) return;
            var root = _library.StorageRoot;
            var directory = GetAutomaticBackupDirectory(root);
            var path = Path.Combine(directory, fileName);
            if (File.Exists(path)) return;
            EnsureAutomaticBackupDirectory(directory);
            _downloads.SaveQueue();
            try { WriteBackup(path, _settingsDirectory, root, token, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { return; }
            created = true;
            PruneAutomaticBackups(directory);
        });
        return created;
    }

    private string GetAutomaticBackupDirectory(string root)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return Path.Combine(_settingsDirectory, "backups", "automatic", key);
    }

    private static void EnsureAutomaticBackupDirectory(string directory)
    {
        var current = new DirectoryInfo(directory);
        for (var level = 0; level < 3; level++, current = current.Parent!)
        {
            if (current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("自动备份目录不能通过链接指向其他位置。");
        }
        Directory.CreateDirectory(directory);
    }

    private static void PruneAutomaticBackups(string directory)
    {
        var snapshots = new DirectoryInfo(directory).EnumerateFiles("*.zip")
            .Where(file => !file.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            .OrderByDescending(file => file.Name, StringComparer.Ordinal)
            .Skip(AutomaticBackupRetention);
        foreach (var snapshot in snapshots) snapshot.Delete();
    }

    public void Dispose()
    {
        lock (_backupTimerLock)
        {
            if (_disposed) return;
            _disposed = true;
            _settings.AutomaticBackupChanged -= OnAutomaticBackupChanged;
            _backupTimer?.Dispose();
            _backupRun?.Cancel();
        }
    }
}
