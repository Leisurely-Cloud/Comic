using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Comic.WinUI.Services;
using Comic.WinUI.Models;
using Comic.WinUI.Services.Native;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Comic.WinUI.Tests.Services;

[TestClass]
public sealed class DataMaintenanceServiceTests
{
    private string _root = null!;
    private string _settingsDir = null!;
    private string _libraryDir = null!;
    private string _mangaDir = null!;
    private ApplicationSettingsService _settings = null!;
    private LibraryStorageService _library = null!;
    private DownloadSchedulerService _scheduler = null!;
    private DataMaintenanceService _service = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "ComicMaintenanceTests", Guid.NewGuid().ToString("N"));
        _settingsDir = Path.Combine(_root, "settings");
        _libraryDir = Path.Combine(_root, "library");
        _mangaDir = Path.Combine(_libraryDir, "漫画");
        var chapter = Path.Combine(_mangaDir, "001_第一话");
        Directory.CreateDirectory(chapter);
        File.WriteAllBytes(Path.Combine(chapter, "001.jpg"), [1, 2, 3]);
        _settings = new ApplicationSettingsService(_settingsDir);
        _settings.UpdateStorageRoot(_libraryDir);
        _library = new LibraryStorageService(_libraryDir);
        _library.ToggleFavorite(_mangaDir);
        _client = new HttpClient();
        _scheduler = new DownloadSchedulerService(new JmComicService(_client), _library, _settings);
        _service = new DataMaintenanceService(_settings, _library, _scheduler);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _service.Dispose(); _scheduler.Dispose(); _library.Dispose(); _client.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [TestMethod]
    public void Backup_RestoresFollowsAndAcceptsOlderArchivesWithoutThem()
    {
        var older = Path.Combine(_root, "before-follows.zip");
        _service.ExportBackup(older);

        var follows = new LibraryFollowService(_settingsDir);
        var id = LibraryFollowService.GetMangaId("https://18comic.vip/album/00123")!;
        Assert.AreEqual("123", id);
        follows.SetFollowing(id, "关注样本", true);
        follows.SetFollowing("123", "重复来源", true);
        Assert.AreEqual("关注样本", follows.GetFollows().Single().Title);

        _service.StageRestore(older);
        StringAssert.Contains(DataMaintenanceService.ApplyPendingRestore(_settingsDir)!, "恢复完成");
        Assert.IsTrue(new LibraryFollowService(_settingsDir).IsFollowing(id));
        var backup = Path.Combine(_root, "with-follows.zip");
        _service.ExportBackup(backup);

        follows.SetFollowing(id, "关注样本", false);
        Assert.AreEqual(0, new LibraryFollowService(_settingsDir).Count);
        _service.StageRestore(backup);
        StringAssert.Contains(DataMaintenanceService.ApplyPendingRestore(_settingsDir)!, "恢复完成");
        Assert.IsTrue(new LibraryFollowService(_settingsDir).IsFollowing(id));
    }

    [TestMethod]
    public void QuickSetup_InvalidTargetLeavesExistingChoicesIntact()
    {
        var target = Path.Combine(_root, "unusable-library");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, ".comic_state"), "blocks state directory");
        var backend = new BackendClient(new JmComicService(_client), _scheduler, _library,
            new CbzExportService(_library), new ReaderService(_library), _settings);

        Assert.ThrowsExactly<IOException>(() => backend.ApplyQuickSetup(target, 5, true));
        Assert.AreEqual(_libraryDir, _library.StorageRoot);
        Assert.AreEqual(_libraryDir, _settings.StorageRoot);
        Assert.AreEqual(2, _settings.MaxConcurrentDownloadTasks);
        Assert.IsFalse(_settings.NotifyDownloadBatches);

        File.Delete(Path.Combine(target, ".comic_state"));
        _settings.UpdateDownloadPlan(2, 1024, true, TimeSpan.FromHours(3));
        backend.ApplyQuickSetup(target, 5, true);
        var reloaded = new ApplicationSettingsService(_settingsDir);
        Assert.AreEqual(target, _library.StorageRoot);
        Assert.AreEqual(target, reloaded.StorageRoot);
        Assert.AreEqual(5, reloaded.MaxConcurrentDownloadTasks);
        Assert.IsTrue(reloaded.NotifyDownloadBatches);
        Assert.AreEqual(1024, reloaded.DownloadSpeedLimitKbps);
        Assert.IsTrue(reloaded.DownloadScheduleEnabled);
    }

    [TestMethod]
    public void AutomaticBackup_RetainsSevenDatesPerLibraryAndCanBeRestored()
    {
        var start = new DateOnly(2026, 1, 1);
        Assert.IsFalse(_service.TryCreateAutomaticBackup(start));
        _settings.UpdateAutomaticBackups(true);
        Assert.IsTrue(new ApplicationSettingsService(_settingsDir).AutomaticBackupsEnabled);
        Assert.IsTrue(_service.TryCreateAutomaticBackup(start));
        var directory = _service.AutomaticBackupDirectory;
        var manual = Path.Combine(directory, "manual-export.zip");
        _service.ExportBackup(manual);
        Assert.IsFalse(_service.TryCreateAutomaticBackup(start));

        for (var i = 1; i <= DataMaintenanceService.AutomaticBackupRetention; i++)
            Assert.IsTrue(_service.TryCreateAutomaticBackup(start.AddDays(i)));

        Assert.AreEqual(8, Directory.GetFiles(directory, "*.zip").Length);
        Assert.IsTrue(File.Exists(manual));
        Assert.IsFalse(File.Exists(Path.Combine(directory, "2026-01-01.zip")));
        var latest = Path.Combine(directory, "2026-01-08.zip");
        Assert.AreEqual(1, _service.PreviewBackup(latest).MangaCount);
        _service.StageRestore(latest);
        Assert.IsTrue(_service.HasPendingRestore);
        Assert.IsFalse(_service.TryCreateAutomaticBackup(start.AddDays(8)));
        _service.CancelRestore();

        var newRoot = Path.Combine(_root, "second-library");
        _library.SwitchStorageRoot(newRoot);
        _scheduler.ReloadHistoryForStorageChange();
        Assert.IsTrue(_service.TryCreateAutomaticBackup(start));
        Assert.AreNotEqual(directory, _service.AutomaticBackupDirectory);
        Assert.AreEqual(1, Directory.GetFiles(_service.AutomaticBackupDirectory, "*.zip").Length);
        Assert.AreEqual(8, Directory.GetFiles(directory, "*.zip").Length);
    }

    [TestMethod]
    public void AutomaticBackup_SkipsBusyLibraryAndRetriesOnItsNextCheck()
    {
        var day = new DateOnly(2026, 1, 1);
        _settings.UpdateAutomaticBackups(true);
        _scheduler.RunWithIdleLibrary(() =>
        {
            Assert.IsFalse(_service.TryCreateAutomaticBackup(day));
            Assert.IsFalse(Directory.Exists(_service.AutomaticBackupDirectory));
            return true;
        });
        Assert.IsTrue(_service.TryCreateAutomaticBackup(day));
    }

    [TestMethod]
    public void Diagnostics_ExportsOnlyAllowlistedStatesAndCounts()
    {
        const string sensitive = "private-sentinel";
        var folder = Path.Combine(_root, "diagnostic-library");
        var stateDirectory = Path.Combine(folder, ".comic_state");
        Directory.CreateDirectory(stateDirectory);
        var task = new DownloadTaskDto
        {
            Id = sensitive,
            MangaTitle = sensitive,
            Url = "https://example.test/" + sensitive,
            Status = "failed",
            StatusText = sensitive,
            TaskError = new ApiError { Code = "download_failed", Message = sensitive },
            Logs = [new DownloadLogEntry { Message = sensitive }],
            Chapters = [new DownloadChapterProgressDto { Title = sensitive, DirectoryName = sensitive, Error = sensitive }],
        };
        File.WriteAllText(Path.Combine(stateDirectory, "task_queue.json"), JsonSerializer.Serialize(new[]
        {
            new DownloadSchedulerService.QueueItem
            {
                Request = new DownloadCreateRequest { Url = "https://18comic.vip/album/1234" },
                Task = task,
            },
        }));
        using var library = new LibraryStorageService(folder);
        using var downloads = new DownloadSchedulerService(new JmComicService(_client), library, _settings);
        var updater = new AppUpdateService(_client);
        var path = Path.Combine(_root, "diagnostics.zip");
        new DiagnosticArchiveService(updater, _settings, downloads).Export(path);

        using (var zip = ZipFile.OpenRead(path))
        {
            Assert.AreEqual("diagnostics.json", zip.Entries.Single().FullName);
            using var json = JsonDocument.Parse(zip.Entries.Single().Open());
            Assert.IsFalse(json.RootElement.GetRawText().Contains(sensitive, StringComparison.Ordinal));
            var queue = json.RootElement.GetProperty("queue");
            Assert.AreEqual(1, queue.GetProperty("total").GetInt32());
            Assert.AreEqual(1, queue.GetProperty("byStatus").GetProperty("failed").GetInt32());
            Assert.AreEqual(1, queue.GetProperty("byErrorType").GetProperty("download_failed").GetInt32());
        }

        DiagnosticArchiveService.WriteArchive(path, "1.2.3", 2, false, false, false,
            [(sensitive, sensitive)]);
        using var unknownZip = ZipFile.OpenRead(path);
        using var unknown = JsonDocument.Parse(unknownZip.Entries.Single().Open());
        Assert.IsFalse(unknown.RootElement.GetRawText().Contains(sensitive, StringComparison.Ordinal));
        Assert.AreEqual(1, unknown.RootElement.GetProperty("queue").GetProperty("byErrorType").GetProperty("other").GetInt32());
    }

    [TestMethod]
    public void Backup_RoundTripRestoresOnRestartAndKeepsImagesAndPreRestoreCopy()
    {
        var progress = new ReadingProgressService(_settingsDir);
        progress.Save(_mangaDir, "001_第一话", 7);
        File.WriteAllText(Path.Combine(_settingsDir, "secret.txt"), "credential-must-not-export");
        var zip = Path.Combine(_root, "data.zip");
        _service.ExportBackup(zip);
        using (var archive = ZipFile.OpenRead(zip))
        {
            Assert.IsFalse(archive.Entries.Any(entry => entry.FullName.EndsWith(".jpg") || entry.FullName.Contains("secret")));
        }
        Assert.AreEqual(1, _service.PreviewBackup(zip).MangaCount);
        _library.ToggleFavorite(_mangaDir);
        progress.Save(_mangaDir, "001_第一话", 9);
        _service.StageRestore(zip);
        Assert.IsFalse(_library.LoadLibraryMetadata(_mangaDir)!.IsFavorite);
        Assert.IsTrue(_service.HasPendingRestore);
        var status = DataMaintenanceService.ApplyPendingRestore(_settingsDir);
        Assert.IsTrue(status!.Contains("恢复完成"));
        Assert.IsTrue(_library.LoadLibraryMetadata(_mangaDir)!.IsFavorite);
        Assert.AreEqual(7, new ReadingProgressService(_settingsDir).Get(_mangaDir)!.PageIndex);
        Assert.AreEqual(1, Directory.GetFiles(Path.Combine(_settingsDir, "backups"), "*.zip").Length);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(_mangaDir, "001_第一话", "001.jpg")));
        Assert.IsFalse(_service.HasPendingRestore);
    }

    [TestMethod]
    public void Backup_RestoresReadingStatusesWithAndWithoutSavedPages()
    {
        var progress = new ReadingProgressService(_settingsDir);
        var unopened = Path.Combine(_libraryDir, "尚未打开");
        progress.Save(_mangaDir, "001_第一话", 7);
        Assert.IsTrue(progress.SetReadingStatus(_mangaDir, ReadingStatus.ToRead));
        Assert.IsTrue(progress.SetReadingStatus(unopened, ReadingStatus.Read));
        var zip = Path.Combine(_root, "reading-status.zip");
        _service.ExportBackup(zip);

        Assert.IsTrue(progress.SetReadingStatus(_mangaDir, ReadingStatus.Read));
        Assert.IsTrue(progress.SetReadingStatus(unopened, ReadingStatus.ToRead));
        _service.StageRestore(zip);
        StringAssert.Contains(DataMaintenanceService.ApplyPendingRestore(_settingsDir)!, "恢复完成");

        var restored = new ReadingProgressService(_settingsDir);
        Assert.AreEqual(ReadingStatus.ToRead, restored.GetReadingStatus(_mangaDir));
        Assert.AreEqual(7, restored.Get(_mangaDir)!.PageIndex);
        Assert.AreEqual(ReadingStatus.Read, restored.GetReadingStatus(unopened));
        Assert.IsNull(restored.Get(unopened));
    }

    [TestMethod]
    public void OlderReadingProgressBackup_InfersReadingWithoutLosingSavedPage()
    {
        var path = Path.Combine(_settingsDir, "reading-progress.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            Entries = new[] { new ReadingProgressEntry(_mangaDir, "001_第一话", 4, DateTimeOffset.UtcNow) },
        }));
        var zip = Path.Combine(_root, "older-progress.zip");
        _service.ExportBackup(zip);
        Assert.IsTrue(new ReadingProgressService(_settingsDir).SetReadingStatus(_mangaDir, ReadingStatus.Read));
        _service.StageRestore(zip);
        StringAssert.Contains(DataMaintenanceService.ApplyPendingRestore(_settingsDir)!, "恢复完成");

        var restored = new ReadingProgressService(_settingsDir);
        Assert.AreEqual(ReadingStatus.Reading, restored.GetReadingStatus(_mangaDir));
        Assert.AreEqual(4, restored.Get(_mangaDir)!.PageIndex);
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("[null]")]
    [DataRow("[{\"RootDirectory\":\"manga\",\"Status\":99}]")]
    public void RepairPreview_RejectsMalformedReadingStatusesAndUsesValidBackup(string statuses)
    {
        var progress = new ReadingProgressService(_settingsDir);
        Assert.IsTrue(progress.SetReadingStatus(_mangaDir, ReadingStatus.Read));
        var path = Path.Combine(_settingsDir, "reading-progress.json");
        File.Copy(path, path + ".bak");
        File.WriteAllText(path, "{\"Entries\":[],\"Statuses\":" + statuses + "}");

        var issue = _service.PreviewRepairs().Single(item => item.CanRepair);
        Assert.AreEqual(1, _service.StageRepairs([issue]));
        StringAssert.Contains(DataMaintenanceService.ApplyPendingRestore(_settingsDir)!, "恢复完成");
        Assert.AreEqual(ReadingStatus.Read, new ReadingProgressService(_settingsDir).GetReadingStatus(_mangaDir));
    }

    [TestMethod]
    public void BackupRejectsTamperingAndTraversalBeforeStaging()
    {
        var zip = Path.Combine(_root, "data.zip");
        _service.ExportBackup(zip);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
        {
            var entry = archive.GetEntry("app/app-settings.json")!;
            entry.Delete();
            using var writer = new StreamWriter(archive.CreateEntry("app/app-settings.json").Open());
            writer.Write("{}");
        }
        Assert.ThrowsExactly<InvalidDataException>(() => _service.StageRestore(zip));
        Assert.IsFalse(_service.HasPendingRestore);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
        {
            using var writer = new StreamWriter(archive.CreateEntry("app/../../outside.json").Open());
            writer.Write("{}");
        }
        Assert.ThrowsExactly<InvalidDataException>(() => _service.PreviewBackup(zip));
    }

    [TestMethod]
    public void Backup_IncludesPersonalOrganizationAndBookmarksWithoutImages()
    {
        var bookmarks = new ReadingBookmarkService(_settingsDir);
        bookmarks.Save(_mangaDir, "001_第一话", "第一话", 0, "保留备注");
        var organization = new LibraryOrganizationService(_settingsDir);
        var shelf = organization.SaveShelf(null, "待看");
        organization.SetBooks([_mangaDir], [shelf.Id], ["长篇"]);
        var zip = Path.Combine(_root, "personal.zip");
        _service.ExportBackup(zip);
        using (var archive = ZipFile.OpenRead(zip))
        {
            Assert.IsNotNull(archive.GetEntry("app/reading-bookmarks.json"));
            Assert.IsNotNull(archive.GetEntry("app/library-organization.json"));
            Assert.IsFalse(archive.Entries.Any(entry => entry.FullName.EndsWith(".jpg")));
        }
        bookmarks.Save(_mangaDir, "001_第一话", "第一话", 0, "后来修改");
        organization.SetBooks([_mangaDir], [], []);
        _service.StageRestore(zip);
        StringAssert.Contains(DataMaintenanceService.ApplyPendingRestore(_settingsDir)!, "恢复完成");
        Assert.AreEqual("保留备注", new ReadingBookmarkService(_settingsDir).Get(_mangaDir).Single().Note);
        Assert.IsTrue(new LibraryOrganizationService(_settingsDir).Matches(_mangaDir, shelf.Id, "长篇"));
    }

    [TestMethod]
    public void OlderBackupWithoutPersonalFiles_DoesNotEraseNewPersonalData()
    {
        var zip = Path.Combine(_root, "older.zip");
        _service.ExportBackup(zip);
        var bookmarks = new ReadingBookmarkService(_settingsDir);
        bookmarks.Save(_mangaDir, "001_第一话", "第一话", 0, "新功能备注");
        var organization = new LibraryOrganizationService(_settingsDir);
        var shelf = organization.SaveShelf(null, "后来创建");
        organization.SetBooks([_mangaDir], [shelf.Id], ["保留"]);
        _service.StageRestore(zip);
        StringAssert.Contains(DataMaintenanceService.ApplyPendingRestore(_settingsDir)!, "恢复完成");
        Assert.AreEqual("新功能备注", new ReadingBookmarkService(_settingsDir).Get(_mangaDir).Single().Note);
        Assert.IsTrue(new LibraryOrganizationService(_settingsDir).Matches(_mangaDir, shelf.Id, "保留"));
    }

    [TestMethod]
    public void Backup_RestoresRecentArchivesWithoutIncludingArchiveContents()
    {
        var archivePath = Path.Combine(_root, "最近阅读.cbz");
        File.WriteAllBytes(archivePath, [4, 5, 6]);
        var recent = new RecentArchiveService(_settingsDir);
        Assert.IsTrue(recent.RecordOpened(archivePath));
        var zip = Path.Combine(_root, "recent-backup.zip");
        _service.ExportBackup(zip);
        using (var archive = ZipFile.OpenRead(zip))
        {
            Assert.IsNotNull(archive.GetEntry("app/recent-archives.json"));
            Assert.IsFalse(archive.Entries.Any(entry => entry.FullName.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase)));
        }
        Assert.IsTrue(recent.Clear());
        _service.StageRestore(zip);
        StringAssert.Contains(DataMaintenanceService.ApplyPendingRestore(_settingsDir)!, "恢复完成");

        Assert.AreEqual(archivePath, new RecentArchiveService(_settingsDir).GetAll().Single().FilePath);
        CollectionAssert.AreEqual(new byte[] { 4, 5, 6 }, File.ReadAllBytes(archivePath));
    }

    [TestMethod]
    public void OlderBackupWithoutRecentArchives_PreservesNewHistory()
    {
        var zip = Path.Combine(_root, "before-recent-archives.zip");
        _service.ExportBackup(zip);
        var archive = Path.Combine(_root, "new.cbz");
        Assert.IsTrue(new RecentArchiveService(_settingsDir).RecordOpened(archive));
        _service.StageRestore(zip);
        StringAssert.Contains(DataMaintenanceService.ApplyPendingRestore(_settingsDir)!, "恢复完成");

        Assert.AreEqual(archive, new RecentArchiveService(_settingsDir).GetAll().Single().FilePath);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"Entries\":null}")]
    [DataRow("{\"Entries\":[null]}")]
    [DataRow("{\"Entries\":[{\"FilePath\":\"relative.cbz\",\"LastOpenedAtUtc\":\"2026-10-22T00:00:00Z\"}]}")]
    public void RepairPreview_RejectsInvalidRecentArchiveSchemaAndRestoresValidBackup(string malformed)
    {
        var archive = Path.Combine(_root, "Book.cbz");
        Assert.IsTrue(new RecentArchiveService(_settingsDir).RecordOpened(archive));
        var path = Path.Combine(_settingsDir, "recent-archives.json");
        File.Copy(path, path + ".bak");
        File.WriteAllText(path, malformed);

        var issue = _service.PreviewRepairs().Single(item => item.CanRepair);
        Assert.AreEqual(path, issue.Path);
        Assert.AreEqual(1, _service.StageRepairs([issue]));
        StringAssert.Contains(DataMaintenanceService.ApplyPendingRestore(_settingsDir)!, "恢复完成");
        Assert.AreEqual(archive, new RecentArchiveService(_settingsDir).GetAll().Single().FilePath);
    }

    [TestMethod]
    public void RepairPreview_PreservesDamagedDataAndRevalidatesChanges()
    {
        var path = Path.Combine(_settingsDir, "search-history.json");
        new SearchHistoryService(_settingsDir).Add("旧关键词", SiteCatalog.Key, SiteCatalog.DisplayName);
        new SearchHistoryService(_settingsDir).Add("新关键词", SiteCatalog.Key, SiteCatalog.DisplayName);
        File.WriteAllText(path, "broken");
        var preview = _service.PreviewRepairs();
        Assert.AreEqual(1, preview.Count);
        Assert.IsTrue(preview[0].CanRepair);
        Assert.AreEqual("broken", File.ReadAllText(path));
        File.WriteAllText(path, "changed-broken");
        Assert.ThrowsExactly<InvalidOperationException>(() => _service.StageRepairs(preview));
        Assert.AreEqual(1, _service.StageRepairs(_service.PreviewRepairs()));
        Assert.AreEqual("changed-broken", File.ReadAllText(path));
        Assert.IsTrue(DataMaintenanceService.ApplyPendingRestore(_settingsDir)!.Contains("恢复完成"));
        Assert.IsTrue(new SearchHistoryService(_settingsDir).GetAll().Any(entry => entry.Keyword == "旧关键词"));
        Assert.IsTrue(Directory.GetFiles(_settingsDir, "search-history.json.corrupt-*").Length > 0);
    }

    [TestMethod]
    public void BackupForOtherLibrary_IsRejectedAndCancelLeavesDataUntouched()
    {
        var zip = Path.Combine(_root, "data.zip");
        _service.ExportBackup(zip);
        _service.StageRestore(zip);
        _service.CancelRestore();
        Assert.IsFalse(_service.HasPendingRestore);
        _library.SwitchStorageRoot(Path.Combine(_root, "other"));
        Assert.ThrowsExactly<InvalidOperationException>(() => _service.StageRestore(zip));
    }

    [TestMethod]
    public void DamagedJsonWithoutBackup_AndIncompleteImagesAreReportOnly()
    {
        File.WriteAllText(Path.Combine(_settingsDir, "reader-preferences.json"), "broken");
        File.WriteAllBytes(Path.Combine(_mangaDir, "001_第一话", "002.jpg"), []);
        File.WriteAllBytes(Path.Combine(_mangaDir, "001_第一话", "003.jpg.part"), [5]);
        var preview = _service.PreviewRepairs();
        Assert.AreEqual(3, preview.Count);
        Assert.IsFalse(preview.Any(issue => issue.CanRepair));
        Assert.AreEqual(0, _service.StageRepairs(preview));
        Assert.IsFalse(_service.HasPendingRestore);
        Assert.IsTrue(File.Exists(Path.Combine(_mangaDir, "001_第一话", "003.jpg.part")));
    }

    [TestMethod]
    public void InterruptedRestore_RollsBackPersistedOriginalsOnNextStartup()
    {
        var path = Path.Combine(_settingsDir, "search-history.json");
        var before = Encoding.UTF8.GetBytes("[]");
        var backup = Encoding.UTF8.GetBytes("[ ]");
        var journal = new DataMaintenanceService.RestoreJournal
        {
            StorageRoot = _libraryDir,
            Files = new()
            {
                ["app/search-history.json"] = new() { Primary = before, Backup = backup },
                ["app/reader-preferences.json"] = new(),
            },
        };
        AtomicJsonFile.Write(Path.Combine(_settingsDir, "restore-transaction.json"), journal);
        File.WriteAllText(path, "[{}]");
        File.WriteAllText(path + ".bak", "[{}]");
        File.WriteAllText(Path.Combine(_settingsDir, "reader-preferences.json"), "{}");
        Assert.IsTrue(DataMaintenanceService.ApplyPendingRestore(_settingsDir)!.Contains("已回滚"));
        CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
        CollectionAssert.AreEqual(backup, File.ReadAllBytes(path + ".bak"));
        Assert.IsFalse(File.Exists(Path.Combine(_settingsDir, "reader-preferences.json")));
        Assert.IsNull(DataMaintenanceService.ApplyPendingRestore(_settingsDir));
    }

    [TestMethod]
    public void RestoreFailureLeavesExistingDataUntouched()
    {
        var zip = Path.Combine(_root, "data.zip");
        _service.ExportBackup(zip);
        _service.StageRestore(zip);
        _library.ToggleFavorite(_mangaDir);
        var settingsBefore = File.ReadAllText(Path.Combine(_settingsDir, "app-settings.json"));
        Directory.Delete(_mangaDir, true);
        Assert.IsTrue(DataMaintenanceService.ApplyPendingRestore(_settingsDir)!.Contains("未完成"));
        Assert.AreEqual(settingsBefore, File.ReadAllText(Path.Combine(_settingsDir, "app-settings.json")));
        Assert.IsFalse(_service.HasPendingRestore);
        Assert.AreEqual(1, Directory.GetFiles(_settingsDir, "pending-restore.zip.failed-*").Length);
    }
}
