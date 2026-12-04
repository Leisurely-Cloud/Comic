using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Comic.WinUI.Services.Native;

namespace Comic.WinUI.Services;

internal sealed class DiagnosticArchiveService(
    AppUpdateService appUpdate, ApplicationSettingsService settings, DownloadSchedulerService downloads)
{
    internal void Export(string destination) =>
        WriteArchive(destination, appUpdate.CurrentVersion, settings.MaxConcurrentDownloadTasks,
            settings.DownloadScheduleEnabled, settings.ResumeDownloadsOnStartup, settings.AutomaticBackupsEnabled,
            downloads.ReadDiagnosticTaskStates());

    internal static void WriteArchive(string destination, string version, int maxTasks,
        bool scheduled, bool resume, bool automaticBackups, IEnumerable<(string Status, string? ErrorCode)> tasks)
    {
        var queue = new Dictionary<string, int>(StringComparer.Ordinal);
        var errors = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (status, errorCode) in tasks)
        {
            var state = status switch
            {
                "pending" or "scheduled" or "running" or "pausing" or "paused" or "stopping"
                    or "stopped" or "completed" or "partial" or "failed" => status,
                _ => "other",
            };
            queue[state] = queue.GetValueOrDefault(state) + 1;
            if (!string.IsNullOrEmpty(errorCode))
            {
                var type = errorCode == "download_failed" ? "download_failed" : "other";
                errors[type] = errors.GetValueOrDefault(type) + 1;
            }
        }

        var report = new
        {
            schemaVersion = 1,
            appVersion = version,
            windowsVersion = Environment.OSVersion.Version.ToString(),
            osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
            processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            downloadSettings = new { maxConcurrentTasks = maxTasks, scheduled, resumeOnStartup = resume, automaticBackups },
            queue = new { total = queue.Values.Sum(), byStatus = queue, byErrorType = errors },
        };

        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            using (var entry = zip.CreateEntry("diagnostics.json").Open())
                JsonSerializer.Serialize(entry, report, new JsonSerializerOptions { WriteIndented = true });
            File.Move(temporary, destination, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
