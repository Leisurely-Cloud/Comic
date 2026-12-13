using Comic.WinUI.Models;
using Comic.WinUI.Services;
using Comic.WinUI.Services.Native;
using Comic.WinUI.Tests.Services;
using Comic.WinUI.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Comic.WinUI.Tests.ViewModels;

[TestClass]
public sealed class LibraryPageViewModelTests
{
    private string _directory = null!;
    private string _libraryRoot = null!;
    private HttpClient _http = null!;
    private JmComicService _jm = null!;
    private LibraryStorageService _library = null!;
    private DownloadSchedulerService _scheduler = null!;
    private CbzExportService _exporter = null!;
    private LibraryPageViewModel _viewModel = null!;
    private BackendClient _client = null!;
    private ApplicationSettingsService _settings = null!;
    private ReadingProgressService _progress = null!;
    private RecentArchiveService _recentArchives = null!;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "Comic.WinUI.Tests", Guid.NewGuid().ToString("N"));
        _libraryRoot = Path.Combine(_directory, "library");
        for (var index = 0; index < 21; index++)
        {
            var chapter = Path.Combine(_libraryRoot, $"漫画{index:00}", "001_第一章");
            Directory.CreateDirectory(chapter);
            File.WriteAllBytes(Path.Combine(chapter, "001.jpg"), [1]);
        }
        _settings = TestServiceFactory.CreateSettings(Path.Combine(_directory, "settings"));
        _progress = new(_settings);
        _recentArchives = new(_settings);
        _http = new(FakeHttpMessageHandler.AlwaysFails());
        _jm = new(_http);
        _library = TestServiceFactory.CreateLibrary(_libraryRoot);
        _scheduler = TestServiceFactory.CreateScheduler(_jm, _library);
        _exporter = TestServiceFactory.CreateExporter(_library);
        _client = TestServiceFactory.CreateClient(_jm, _scheduler, _library, _exporter,
            TestServiceFactory.CreateReader(_library), _settings, readingProgress: _progress);
        _viewModel = new(_client, new(_client), _settings, _progress, recentArchives: _recentArchives);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _scheduler.Dispose(); _exporter.Dispose(); _library.Dispose(); _jm.Dispose(); _http.Dispose();
        Directory.Delete(_directory, true);
    }

    [TestMethod]
    public async Task QuickSearch_CombinesRecentLibraryBooksAndOfflineArchiveHistoryBeforeTheLimit()
    {
        var local = Path.Combine(_libraryRoot, "漫画00");
        _progress.Save(local, "001_第一章", 4);
        var archive = Path.Combine(_directory, "外置磁盘", "卷 007.cbz");
        var archiveReadAt = DateTimeOffset.UnixEpoch.AddDays(1);
        var historyPath = Path.Combine(_settings.SettingsDirectory, "recent-archives.json");
        await File.WriteAllTextAsync(historyPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            Entries = new[] { new { FilePath = archive, DisplayTitle = "山间图志", LastOpenedAtUtc = archiveReadAt } },
        }));
        var history = new RecentArchiveService(_settings);
        var lookup = new QuickLibrarySearch(_client, history, _progress);

        var matches = await lookup.FindAsync("", CancellationToken.None);

        Assert.AreEqual(22, matches.Total);
        Assert.AreEqual(20, matches.Items.Count);
        Assert.IsFalse(matches.LibraryUnavailable);
        Assert.AreEqual(local, matches.Items[0].Path);
        Assert.AreEqual("书库 · 第一章 · 第 5 页", matches.Items[0].Subtitle);
        Assert.AreEqual(archive, matches.Items[1].Path);
        Assert.AreEqual("山间图志", matches.Items[1].Title);
        Assert.IsTrue(matches.Items[1].IsArchive);
        Assert.IsFalse(File.Exists(archive));

        _progress.Save(archive, "合集/番外", 8);
        var byTitle = (await lookup.FindAsync("山间", CancellationToken.None)).Items.Single();
        var byFileName = (await lookup.FindAsync("卷 007.CBZ", CancellationToken.None)).Items.Single();
        Assert.AreEqual(byTitle, byFileName);
        Assert.AreEqual("CBZ · 番外 · 第 9 页", byTitle.Subtitle);
        Assert.AreEqual(_progress.Get(archive)?.UpdatedAtUtc, byTitle.LastReadAt);
    }

    [TestMethod]
    public async Task QuickSearch_ReconcilesCachedMatchesAfterFilesChange()
    {
        var lookup = new QuickLibrarySearch(_client, _recentArchives, _progress);
        Assert.IsFalse((await lookup.FindAsync("漫画00", CancellationToken.None, snapshotOnly: true)).HasSnapshot);
        Assert.AreEqual(1, (await lookup.FindAsync("漫画00", CancellationToken.None)).Total);
        Directory.Delete(Path.Combine(_libraryRoot, "漫画00"), true);
        var chapter = Path.Combine(_libraryRoot, "漫画00 新增", "001_第一章");
        Directory.CreateDirectory(chapter);
        File.WriteAllBytes(Path.Combine(chapter, "001.jpg"), [1]);

        var cached = await lookup.FindAsync("漫画00", CancellationToken.None, snapshotOnly: true);
        Assert.IsTrue(cached.HasSnapshot);
        Assert.AreEqual("漫画00", cached.Items.Single().Title);
        var refreshed = await lookup.FindAsync("漫画00", CancellationToken.None);
        Assert.AreEqual("漫画00 新增", refreshed.Items.Single().Title);
    }

    [TestMethod]
    public async Task QuickSearch_PreservesExactJmPriorityAndPropagatesCancellation()
    {
        var local = Path.Combine(_libraryRoot, "漫画00");
        await File.WriteAllTextAsync(Path.Combine(local, "元数据.json"),
            """{"manga_title":"下载漫画","manga_url":"https://18comic.vip/album/123456"}""");
        var archive = Path.Combine(_directory, "JM123456 特别篇.zip");
        Assert.IsTrue(_recentArchives.RecordOpened(archive, "特别篇"));
        var lookup = new QuickLibrarySearch(_client, _recentArchives, _progress);

        var results = await lookup.FindAsync("JM123456", CancellationToken.None);

        Assert.AreEqual(2, results.Total);
        Assert.AreEqual(local, results.Items[0].Path);
        Assert.AreEqual(archive, results.Items[1].Path);
        Assert.AreEqual("ZIP", results.Items[1].Subtitle);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => lookup.FindAsync("", cancellation.Token));
    }

    [TestMethod]
    public async Task OrganizeAndSearch_ShareStoreAndApplyFilterBeforePagination()
    {
        await _viewModel.LoadAsync();
        var roots = _viewModel.Items.Take(2).Select(item => item.RootDir).ToArray();
        var shelf = _viewModel.Organization.SaveShelf(null, "待看");
        _viewModel.OrganizeBooks(roots, [shelf.Id], ["测试"]);
        _viewModel.RefreshShelves();
        _viewModel.SelectedShelf = _viewModel.Shelves.Single(item => item.Id == shelf.Id);
        _viewModel.TagFilter = "测试";
        await _viewModel.SearchAsync();
        Assert.AreEqual(2, _viewModel.Items.Count);
        Assert.AreEqual(1, _viewModel.TotalPages);
        Assert.IsTrue(_viewModel.Items.All(item => item.OrganizationText == "待看 · #测试"));
        Assert.AreEqual("待看 · #测试", _viewModel.SelectedOrganizationText);
        _viewModel.Items[0].IsMarked = true;
        await _viewModel.LoadAsync();
        Assert.IsTrue(_viewModel.Items.All(item => !item.IsMarked));
    }

    [TestMethod]
    public async Task SmartShelves_CombineWithSearchAndFilterBeforePagination()
    {
        var downloaded = Path.Combine(_libraryRoot, "漫画00");
        var reading = Path.Combine(_libraryRoot, "漫画01");
        File.WriteAllText(Path.Combine(downloaded, "元数据.json"), """{"completed":true}""");
        Assert.IsTrue(_progress.SetReadingStatus(reading, ReadingStatus.Reading));
        Directory.SetCreationTime(downloaded, DateTime.Today.AddDays(-8));
        _library.InvalidateLibraryCache();

        _viewModel.SmartShelfIndex = (int)LibrarySmartShelf.DownloadedToRead;
        await _viewModel.SearchAsync();
        Assert.AreEqual(downloaded, _viewModel.Items.Single().RootDir);

        _viewModel.SmartShelfIndex = (int)LibrarySmartShelf.ReadingIncomplete;
        await _viewModel.SearchAsync();
        Assert.AreEqual(reading, _viewModel.Items.Single().RootDir);

        _viewModel.SmartShelfIndex = (int)LibrarySmartShelf.AddedThisWeek;
        _viewModel.Keyword = "漫画0";
        await _viewModel.SearchAsync();
        Assert.AreEqual(9, _viewModel.Items.Count);
        Assert.IsFalse(_viewModel.Items.Any(item => item.RootDir == downloaded));
    }

    [TestMethod]
    public async Task Preview_UsesNaturalOrderAndLeavesReadingProgressUntouched()
    {
        var book = Path.Combine(_libraryRoot, "漫画00");
        var chapter = Path.Combine(book, "001_第一章");
        File.WriteAllBytes(Path.Combine(chapter, "009.jpg"), [9]);
        File.WriteAllBytes(Path.Combine(chapter, "010.jpg"), [10]);
        File.WriteAllBytes(Path.Combine(chapter, "100.jpg"), [100]);
        using var cancellation = new CancellationTokenSource();

        var pages = await _viewModel.GetPreviewPagesAsync(book, cancellation.Token);

        CollectionAssert.AreEqual(new[] { "001.jpg", "009.jpg", "010.jpg" },
            pages.Select(Path.GetFileName).ToArray());
        CollectionAssert.AreEqual(new byte[] { 9 }, await _viewModel.GetPreviewImageAsync(pages[1], cancellation.Token));
        Assert.IsNull(_progress.Get(book));
    }

    [TestMethod]
    public async Task RulePreviewFiltersWholeLibraryAndDoesNotWriteUntilApplied()
    {
        var matching = PrepareRuleBook("漫画20", "林青");
        var alreadyThere = PrepareRuleBook("漫画19", "林青");
        var wrongAuthor = PrepareRuleBook("漫画00", "王亮");
        var wrongStatus = PrepareRuleBook("漫画01", "林青");
        var shelf = _viewModel.Organization.SaveShelf(null, "规则书架");
        _viewModel.Organization.SetBooks([matching, wrongAuthor, wrongStatus], [], ["待整理"]);
        _viewModel.Organization.SetBooks([alreadyThere], [shelf.Id], ["待整理"]);
        foreach (var root in new[] { matching, alreadyThere, wrongAuthor })
            Assert.IsTrue(_progress.SetReadingStatus(root, ReadingStatus.Reading));

        var preview = await _client.PreviewShelfRuleAsync(new(shelf.Id, "林", "待整理", ReadingStatus.Reading));

        Assert.AreEqual(matching, preview.Matches.Single().Root);
        Assert.AreEqual(1, preview.AlreadyOnShelf);
        Assert.IsEmpty(_viewModel.Organization.Get(matching).ShelfIds);
        Assert.IsNull(_viewModel.Organization.GetRuleUndo());

        Assert.AreEqual(1, await _client.ApplyShelfRuleAsync(preview));
        CollectionAssert.AreEqual(new[] { shelf.Id }, _viewModel.Organization.Get(matching).ShelfIds);
        CollectionAssert.AreEqual(new[] { "待整理" }, _viewModel.Organization.Get(matching).Tags);
    }

    [TestMethod]
    public async Task StalePreviewIsRejectedBeforeWritingAnyMemberships()
    {
        var book = PrepareRuleBook("漫画20", "林青");
        var shelf = _viewModel.Organization.SaveShelf(null, "待分类");
        _viewModel.Organization.SetBooks([book], [], ["待整理"]);
        var preview = await _client.PreviewShelfRuleAsync(new(shelf.Id, "", "待整理", null));

        _viewModel.Organization.SetBooks([book], [], ["新标签"]);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _client.ApplyShelfRuleAsync(preview));

        Assert.IsEmpty(_viewModel.Organization.Get(book).ShelfIds);
        Assert.IsNull(_viewModel.Organization.GetRuleUndo());
    }

    [TestMethod]
    public async Task RuleUndoSurvivesRestartAndPreservesLaterManualEdits()
    {
        var first = PrepareRuleBook("漫画20", "林青");
        var second = PrepareRuleBook("漫画19", "林青");
        var alreadyThere = PrepareRuleBook("漫画18", "林青");
        var organization = _viewModel.Organization;
        var personal = organization.SaveShelf(null, "个人");
        var target = organization.SaveShelf(null, "规则");
        organization.SetBooks([first, second], [personal.Id], ["旧标签"]);
        organization.SetBooks([alreadyThere], [target.Id], ["已归类"]);

        var preview = await _client.PreviewShelfRuleAsync(new(target.Id, "林青", "", null));
        Assert.AreEqual(2, await _client.ApplyShelfRuleAsync(preview));
        organization.SetBooks([first], [personal.Id, target.Id], ["手动改过"]);

        var restarted = new LibraryOrganizationService(_settings);
        var undo = restarted.GetRuleUndo() ?? throw new AssertFailedException("没有保存撤销记录。");
        Assert.AreEqual(1, undo.Count);
        Assert.AreEqual(1, restarted.UndoRuleAssignment(undo.Id));
        CollectionAssert.AreEquivalent(new[] { personal.Id, target.Id }, restarted.Get(first).ShelfIds);
        CollectionAssert.AreEqual(new[] { "手动改过" }, restarted.Get(first).Tags);
        CollectionAssert.AreEqual(new[] { personal.Id }, restarted.Get(second).ShelfIds);
        CollectionAssert.AreEqual(new[] { "旧标签" }, restarted.Get(second).Tags);
        CollectionAssert.AreEqual(new[] { target.Id }, restarted.Get(alreadyThere).ShelfIds);
        Assert.IsNull(restarted.GetRuleUndo());
    }

    private string PrepareRuleBook(string directory, string author)
    {
        var book = Path.Combine(_libraryRoot, directory);
        File.WriteAllText(Path.Combine(book, "元数据.json"),
            System.Text.Json.JsonSerializer.Serialize(new { authors = new[] { author } }));
        _library.InvalidateLibraryCache(book);
        return book;
    }

    [TestMethod]
    public async Task DownloadRefresh_ReusesUnchangedRowsAndPreservesSelectionAndMarks()
    {
        await _viewModel.LoadAsync();
        var retained = _viewModel.Items[0];
        var changed = _viewModel.Items[1];
        retained.IsMarked = true;
        changed.IsMarked = true;
        _viewModel.SelectedItem = retained;

        File.WriteAllText(Path.Combine(changed.RootDir, "元数据.json"), """{"completed":true}""");
        _library.InvalidateLibraryCache(changed.RootDir);
        await _viewModel.RefreshChangedItemsAsync(CancellationToken.None);

        Assert.AreSame(retained, _viewModel.SelectedItem);
        Assert.IsTrue(retained.IsMarked);
        var replacement = _viewModel.Items.Single(item => item.RootDir == changed.RootDir);
        Assert.AreNotSame(changed, replacement);
        Assert.IsTrue(replacement.Completed);
        Assert.IsTrue(replacement.IsMarked);
    }

    [TestMethod]
    public async Task ShrinkingLibrary_ClampsPageToBackendResult()
    {
        await _viewModel.LoadAsync();
        await _viewModel.NextPage();
        Assert.IsTrue(_viewModel.CanGoPrevious);
        var remaining = _viewModel.Items.Single().RootDir;
        foreach (var directory in Directory.GetDirectories(_libraryRoot).Where(path => path != remaining && !Path.GetFileName(path).StartsWith('.')))
            Directory.Delete(directory, true);
        _library.InvalidateLibraryCache();
        await _viewModel.LoadAsync();
        Assert.IsFalse(_viewModel.CanGoPrevious);
        Assert.IsFalse(_viewModel.CanGoNext);
        StringAssert.Contains(_viewModel.PageSummary, "第 1 / 1 页");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConfirmedDeletion_UsesSnapshotAfterRefreshChangesSelection(bool clearSelection)
    {
        var recycled = new List<string>();
        var recycledRoot = Path.Combine(_directory, "recycled");
        Directory.CreateDirectory(recycledRoot);
        using var library = new LibraryStorageService(_libraryRoot, recycleDirectory: path =>
        {
            var resolvedSource = Path.GetFullPath(path);
            var destination = Path.GetFullPath(Path.Combine(recycledRoot, Path.GetFileName(path)));
            Assert.IsTrue(resolvedSource.StartsWith(Path.GetFullPath(_libraryRoot) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase));
            Assert.IsTrue(destination.StartsWith(Path.GetFullPath(recycledRoot) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase));
            recycled.Add(resolvedSource);
            Directory.Move(resolvedSource, destination);
        });
        using var scheduler = TestServiceFactory.CreateScheduler(_jm, library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var client = TestServiceFactory.CreateClient(_jm, scheduler, library, exporter,
            TestServiceFactory.CreateReader(library), _settings, readingProgress: _progress);
        var viewModel = new LibraryPageViewModel(client, new(client), _settings, _progress);
        await viewModel.LoadAsync();
        var confirmedRoot = viewModel.Items[1].RootDir;
        var confirmedTitle = viewModel.Items[1].Title;
        viewModel.SelectedItem = viewModel.Items[1];

        // A load that was already in flight can complete while the confirmation dialog is open.
        await viewModel.LoadAsync();
        var otherRoot = viewModel.SelectedItem!.RootDir;
        Assert.AreNotEqual(confirmedRoot, otherRoot);
        if (clearSelection) viewModel.SelectedItem = null;
        _progress.Save(confirmedRoot, "001_第一章", 0);
        _progress.Save(otherRoot, "001_第一章", 0);

        await viewModel.DeleteMangaAsync(confirmedRoot, confirmedTitle);

        CollectionAssert.AreEqual(new[] { confirmedRoot }, recycled);
        Assert.IsFalse(Directory.Exists(confirmedRoot));
        Assert.IsTrue(Directory.Exists(otherRoot));
        Assert.IsNull(_progress.Get(confirmedRoot));
        Assert.IsNotNull(_progress.Get(otherRoot));
        StringAssert.Contains(viewModel.LibraryStatus, confirmedTitle);
        Assert.IsFalse(viewModel.IsDeleting);
    }

    [TestMethod]
    public async Task ReadingStatusChange_RefreshesCountsDetailsAndActiveFilter()
    {
        await _viewModel.LoadAsync();
        var selectedRoot = _viewModel.SelectedItem!.RootDir;
        Assert.AreEqual("待读", _viewModel.SelectedReadingStatusText);

        await _viewModel.SetSelectedReadingStatusAsync(ReadingStatus.Read);

        Assert.AreEqual(selectedRoot, _viewModel.SelectedItem?.RootDir);
        Assert.AreEqual("已读", _viewModel.SelectedReadingStatusText);
        Assert.AreEqual(1, _viewModel.ReadCount);
        Assert.AreEqual(20, _viewModel.ToReadCount);
        Assert.AreEqual(ReadingStatus.Read, new ReadingProgressService(_settings).GetReadingStatus(selectedRoot));
        _viewModel.ReadingFilterIndex = 3;
        await _viewModel.SearchAsync();
        Assert.AreEqual(selectedRoot, _viewModel.Items.Single().RootDir);

        await _viewModel.SetSelectedReadingStatusAsync(ReadingStatus.ToRead);

        Assert.AreEqual(0, _viewModel.Items.Count);
        Assert.AreEqual(0, _viewModel.ReadCount);
        Assert.AreEqual(21, _viewModel.ToReadCount);
        Assert.IsFalse(_viewModel.CanSetReadingStatus);
        Assert.AreEqual("未选择漫画", _viewModel.SelectedReadingStatusText);
    }

    [TestMethod]
    public async Task ShowReading_ListsInProgressAndExposesResumeTarget()
    {
        await _viewModel.LoadAsync();
        var first = _viewModel.Items[0].RootDir;
        var second = _viewModel.Items[1].RootDir;
        _progress.Save(first, "001_第一章", 4);
        _progress.Save(second, "001_第一章", 0);
        Assert.IsTrue(_progress.SetReadingStatus(second, ReadingStatus.Read));

        await _viewModel.ShowReadingCommand.ExecuteAsync(null);

        Assert.AreEqual(2, _viewModel.ReadingFilterIndex);
        Assert.AreEqual(first, _viewModel.Items.Single().RootDir);
        Assert.AreEqual("在读", _viewModel.SelectedReadingStatusText);
        Assert.AreEqual(first, _viewModel.ContinueReadingRoot);
        Assert.IsTrue(_viewModel.CanContinueReading);
        Assert.AreEqual(1, _viewModel.ReadingCount);
        Assert.AreEqual(1, _viewModel.ReadCount);
        Assert.AreEqual(19, _viewModel.ToReadCount);
        StringAssert.Contains(_viewModel.SelectedContinueReading, "第 5 页");
    }

    [TestMethod]
    public async Task ReadingStatusSaveFailure_ReportsErrorWithoutChangingCardOrSuccessMessage()
    {
        await _viewModel.LoadAsync();
        var root = _viewModel.SelectedItem!.RootDir;
        Directory.CreateDirectory(Path.Combine(_settings.SettingsDirectory, "reading-progress.json"));

        await _viewModel.SetSelectedReadingStatusAsync(ReadingStatus.Read);

        Assert.AreEqual(ReadingStatus.ToRead, _progress.GetReadingStatus(root));
        Assert.AreEqual("待读", _viewModel.SelectedReadingStatusText);
        Assert.AreEqual(0, _viewModel.ReadCount);
        StringAssert.Contains(_viewModel.PageError, "保存失败");
        Assert.AreEqual(string.Empty, _viewModel.LibraryStatus);
        Assert.IsFalse(_viewModel.IsSettingReadingStatus);
        Assert.IsTrue(_viewModel.CanSetReadingStatus);
    }

    [TestMethod]
    public async Task RecentArchives_ShowSavedProgressAndRetainMissingFilesWithoutAddingLibraryBooks()
    {
        var rootArchive = Path.Combine(_directory, "Root pages.cbz");
        var nestedArchive = Path.Combine(_directory, "Nested chapters.zip");
        var unopenedArchive = Path.Combine(_directory, "Moved or deleted.cbz");
        Assert.IsTrue(_recentArchives.RecordOpened(rootArchive));
        Assert.IsTrue(_recentArchives.RecordOpened(nestedArchive));
        Assert.IsTrue(_recentArchives.RecordOpened(unopenedArchive));
        _progress.Save(rootArchive, "/", 4);
        _progress.Save(nestedArchive, "Book/Chapter 2/", 1);
        await _viewModel.LoadAsync();

        var recent = _viewModel.GetRecentArchives();

        CollectionAssert.AreEqual(new[] { unopenedArchive, nestedArchive, rootArchive }, recent.Select(entry => entry.FilePath).ToArray());
        Assert.AreEqual("Moved or deleted", recent[0].Title);
        Assert.AreEqual("尚无阅读进度", recent[0].ProgressText);
        Assert.AreEqual("Chapter 2 · 第 2 页", recent[1].ProgressText);
        Assert.AreEqual("根目录 · 第 5 页", recent[2].ProgressText);
        Assert.IsTrue(recent.All(entry => !File.Exists(entry.FilePath)), "缺失文件应保留给用户重试或主动移除，枚举历史无需创建文件。");
        Assert.AreEqual(20, _viewModel.Items.Count);
        Assert.AreEqual(21, _viewModel.ToReadCount);
        Assert.AreEqual(0, _viewModel.ReadingCount, "压缩包的阅读进度不应混入目录书库的状态统计。");
        Assert.AreEqual(_recentArchives.GetAll()[0].LastOpenedAtUtc, recent[0].LastOpenedAtUtc);
    }

    [TestMethod]
    public void RecentArchives_RemoveAndClearOnlyHistoryAndPreserveSourceProgressAndPreferences()
    {
        var firstPath = Path.Combine(_directory, "First book.cbz");
        var secondPath = Path.Combine(_directory, "Second book.zip");
        File.WriteAllBytes(firstPath, [1, 2, 3]);
        File.WriteAllBytes(secondPath, [4, 5, 6]);
        Assert.IsTrue(_recentArchives.RecordOpened(firstPath));
        Assert.IsTrue(_recentArchives.RecordOpened(secondPath));
        _progress.Save(firstPath, "/", 1);
        _progress.Save(secondPath, "Chapter 2", 3);
        var firstProgress = _progress.Get(firstPath);
        var secondProgress = _progress.Get(secondPath);
        Assert.IsTrue(_progress.SetReadingStatus(firstPath, ReadingStatus.Read));
        var preferences = new ReaderPreferenceService(_settings);
        preferences.Save(firstPath, new ReaderPreference("strip", true, 170, 140));
        var preferenceBefore = preferences.Get(firstPath, "paged", 100);
        _viewModel.PageError = "旧错误";

        Assert.IsTrue(_viewModel.RemoveRecentArchive(firstPath));
        Assert.AreEqual(string.Empty, _viewModel.PageError);
        Assert.AreEqual(secondPath, _viewModel.GetRecentArchives().Single().FilePath);
        Assert.IsTrue(_viewModel.ClearRecentArchives());

        Assert.AreEqual(0, _viewModel.GetRecentArchives().Count);
        Assert.AreEqual(0, new RecentArchiveService(_settings).GetAll().Count);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(firstPath));
        CollectionAssert.AreEqual(new byte[] { 4, 5, 6 }, File.ReadAllBytes(secondPath));
        Assert.AreEqual(firstProgress, _progress.Get(firstPath));
        Assert.AreEqual(secondProgress, _progress.Get(secondPath));
        Assert.AreEqual(ReadingStatus.Read, _progress.GetReadingStatus(firstPath));
        Assert.AreEqual(preferenceBefore, new ReaderPreferenceService(_settings).Get(firstPath, "paged", 100));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RecentArchives_RemoveOrClearSaveFailureKeepsEntriesAndReportsError(bool clear)
    {
        var path = Path.Combine(_directory, "Retained book.cbz");
        Assert.IsTrue(_recentArchives.RecordOpened(path));
        var before = _viewModel.GetRecentArchives().Single();
        var historyFile = Path.Combine(_settings.SettingsDirectory, "recent-archives.json");
        File.Delete(historyFile);
        Directory.CreateDirectory(historyFile);

        var saved = clear ? _viewModel.ClearRecentArchives() : _viewModel.RemoveRecentArchive(path);

        Assert.IsFalse(saved);
        StringAssert.Contains(_viewModel.PageError, clear ? "清空失败" : "移除失败");
        Assert.AreEqual(before, _viewModel.GetRecentArchives().Single(), "写入失败后界面必须保留原记录供重试。");
    }

    [TestMethod]
    [DataRow(".CBZ")]
    [DataRow(".ZIP")]
    public async Task ArchiveDrop_AcceptsSingleArchiveWithoutOpeningItOrChangingReadingData(string extension)
    {
        var path = Path.Combine(_directory, "Dropped book" + extension);
        using (var archive = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
        using (var stream = archive.CreateEntry("Chapter 2/001.png").Open())
            stream.Write([1, 2, 3, 4]);
        var sourceHash = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path));
        var previousArchive = Path.Combine(_directory, "Previous book.cbz");
        Assert.IsTrue(_recentArchives.RecordOpened(previousArchive));
        _progress.Save(path, "Chapter 2", 3);
        var previousHistory = _recentArchives.GetAll().ToArray();
        var previousProgress = _progress.Get(path);
        var historyPath = Path.Combine(_settings.SettingsDirectory, "recent-archives.json");
        var progressPath = Path.Combine(_settings.SettingsDirectory, "reading-progress.json");
        var historyBytes = File.ReadAllBytes(historyPath);
        var progressBytes = File.ReadAllBytes(progressPath);
        _viewModel.PageError = "旧错误";

        string? resolved;
        // Exclusive access proves the drop resolver does not inspect or open the archive contents.
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            resolved = await _viewModel.ResolveDroppedArchiveAsync(_ => Task.FromResult<IReadOnlyList<ArchiveDropItem>>([new(path, true)]));

        Assert.AreEqual(Path.GetFullPath(path), resolved);
        Assert.AreEqual(string.Empty, _viewModel.PageError);
        Assert.IsFalse(_viewModel.IsResolvingArchiveDrop);
        CollectionAssert.AreEqual(sourceHash, System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        CollectionAssert.AreEqual(previousHistory, _recentArchives.GetAll().ToArray());
        CollectionAssert.AreEqual(historyBytes, File.ReadAllBytes(historyPath));
        CollectionAssert.AreEqual(progressBytes, File.ReadAllBytes(progressPath));
        Assert.AreEqual(previousProgress, _progress.Get(path));
        Assert.AreEqual(previousProgress, new ReadingProgressService(_settings).Get(path));
        Assert.AreEqual(0, _viewModel.Items.Count, "拖放校验不能向目录书库加入归档文件。");
    }

    [TestMethod]
    public async Task ArchiveDrop_AcceptsMissingAbsolutePathAndLeavesActualFileValidationToReader()
    {
        var path = Path.Combine(_directory, "Unavailable device", "Missing book.cbz");
        Assert.IsFalse(File.Exists(path));

        var resolved = await _viewModel.ResolveDroppedArchiveAsync(_ => Task.FromResult<IReadOnlyList<ArchiveDropItem>>([new(path, true)]));

        Assert.AreEqual(path, resolved);
        Assert.AreEqual(string.Empty, _viewModel.PageError);
        Assert.IsFalse(File.Exists(path));
        Assert.IsNull(_progress.Get(path));
        Assert.AreEqual(0, _recentArchives.GetAll().Count);
    }

    [TestMethod]
    [DataRow("empty")]
    [DataRow("multiple")]
    [DataRow("directory")]
    [DataRow("unsupported")]
    [DataRow("relative")]
    [DataRow("blank")]
    [DataRow("whitespace")]
    [DataRow("null-path")]
    public async Task ArchiveDrop_RejectsInputsThatCannotRepresentOneLocalArchive(string input)
    {
        var path = Path.Combine(_directory, "Book.cbz");
        IReadOnlyList<ArchiveDropItem> items = input switch
        {
            "empty" => [],
            "multiple" => [new(path, true), new(Path.Combine(_directory, "Other.zip"), true)],
            "directory" => [new(path, false)],
            "unsupported" => [new(Path.ChangeExtension(path, ".rar"), true)],
            "relative" => [new("Book.cbz", true)],
            "blank" => [new(string.Empty, true)],
            "whitespace" => [new("   ", true)],
            "null-path" => [new(null!, true)],
            _ => throw new ArgumentOutOfRangeException(nameof(input)),
        };

        var resolved = await _viewModel.ResolveDroppedArchiveAsync(_ => Task.FromResult(items));

        Assert.IsNull(resolved);
        Assert.IsFalse(string.IsNullOrWhiteSpace(_viewModel.PageError), "无效拖放应说明原因，而不是静默尝试导航。");
        Assert.IsFalse(_viewModel.IsResolvingArchiveDrop);
        Assert.AreEqual(0, _recentArchives.GetAll().Count);
        Assert.IsNull(_progress.Get(path));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ArchiveDrop_ProviderFailureReportsErrorAndAllowsLaterRequest(bool unauthorized)
    {
        var error = unauthorized ? new UnauthorizedAccessException("denied") : (Exception)new IOException("unavailable");

        var resolved = await _viewModel.ResolveDroppedArchiveAsync(_ => Task.FromException<IReadOnlyList<ArchiveDropItem>>(error));

        Assert.IsNull(resolved);
        Assert.IsFalse(string.IsNullOrWhiteSpace(_viewModel.PageError));
        Assert.IsFalse(_viewModel.IsResolvingArchiveDrop);
        Assert.AreEqual(0, _recentArchives.GetAll().Count);
        var path = Path.Combine(_directory, "Retry.zip");
        Assert.AreEqual(path, await _viewModel.ResolveDroppedArchiveAsync(_ => Task.FromResult<IReadOnlyList<ArchiveDropItem>>([new(path, true)])));
        Assert.AreEqual(string.Empty, _viewModel.PageError);
    }

    [TestMethod]
    public async Task ArchiveDrop_PreCanceledRequestDoesNotInvokeProviderOrPublishError()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var invoked = false;

        var resolved = await _viewModel.ResolveDroppedArchiveAsync(_ =>
        {
            invoked = true;
            return Task.FromResult<IReadOnlyList<ArchiveDropItem>>([]);
        }, cancellation.Token);

        Assert.IsNull(resolved);
        Assert.IsFalse(invoked);
        Assert.IsFalse(_viewModel.IsResolvingArchiveDrop);
        Assert.AreEqual(string.Empty, _viewModel.PageError);
    }

    [TestMethod]
    public async Task ArchiveDrop_WhilePendingDoesNotInvokeSecondProviderOrLoseBusyState()
    {
        var pending = new TaskCompletionSource<IReadOnlyList<ArchiveDropItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPath = Path.Combine(_directory, "First.cbz");
        var first = _viewModel.ResolveDroppedArchiveAsync(_ => pending.Task);
        Assert.IsTrue(_viewModel.IsResolvingArchiveDrop);
        var secondInvoked = false;

        var second = await _viewModel.ResolveDroppedArchiveAsync(_ =>
        {
            secondInvoked = true;
            return Task.FromResult<IReadOnlyList<ArchiveDropItem>>([new(Path.Combine(_directory, "Second.zip"), true)]);
        });

        Assert.IsNull(second);
        Assert.IsFalse(secondInvoked);
        Assert.IsTrue(_viewModel.IsResolvingArchiveDrop);
        pending.SetResult([new(firstPath, true)]);
        Assert.AreEqual(firstPath, await first);
        Assert.IsFalse(_viewModel.IsResolvingArchiveDrop);
        Assert.AreEqual(string.Empty, _viewModel.PageError);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ArchiveDrop_CanceledOldProviderCannotPublishOrClearNewRequest(bool oldProviderFails)
    {
        var oldPending = new TaskCompletionSource<IReadOnlyList<ArchiveDropItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newPending = new TaskCompletionSource<IReadOnlyList<ArchiveDropItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldPath = Path.Combine(_directory, "Old.cbz");
        var newPath = Path.Combine(_directory, "Current.zip");
        CancellationToken oldToken = default;
        var oldRequest = _viewModel.ResolveDroppedArchiveAsync(token =>
        {
            oldToken = token;
            return oldPending.Task;
        });
        Assert.IsTrue(_viewModel.IsResolvingArchiveDrop);

        _viewModel.CancelArchiveDrop();

        Assert.IsTrue(oldToken.IsCancellationRequested);
        Assert.IsFalse(_viewModel.IsResolvingArchiveDrop);
        var newRequest = _viewModel.ResolveDroppedArchiveAsync(_ => newPending.Task);
        Assert.IsTrue(_viewModel.IsResolvingArchiveDrop);
        if (oldProviderFails) oldPending.SetException(new IOException("late failure"));
        else oldPending.SetResult([new(oldPath, true)]);

        Assert.IsNull(await oldRequest, "旧拖放已取消，迟到结果不能成为导航目标。");
        Assert.IsTrue(_viewModel.IsResolvingArchiveDrop, "旧请求的 finally 不能清除新请求的加载状态。");
        Assert.AreEqual(string.Empty, _viewModel.PageError, "旧 provider 的迟到异常不能覆盖新会话界面。");
        newPending.SetResult([new(newPath, true)]);
        Assert.AreEqual(newPath, await newRequest);
        Assert.IsFalse(_viewModel.IsResolvingArchiveDrop);
        Assert.AreEqual(0, _recentArchives.GetAll().Count);
        Assert.IsNull(_progress.Get(oldPath));
        Assert.IsNull(_progress.Get(newPath));
    }

    [TestMethod]
    public async Task ArchiveDrop_CallerCancellationDoesNotPublishProviderCancellationAsFailure()
    {
        using var cancellation = new CancellationTokenSource();
        var pending = new TaskCompletionSource<IReadOnlyList<ArchiveDropItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken providerToken = default;
        var request = _viewModel.ResolveDroppedArchiveAsync(token =>
        {
            providerToken = token;
            return pending.Task;
        }, cancellation.Token);
        Assert.IsTrue(_viewModel.IsResolvingArchiveDrop);

        cancellation.Cancel();
        Assert.IsTrue(providerToken.IsCancellationRequested);
        pending.SetCanceled(providerToken);

        Assert.IsNull(await request);
        Assert.IsFalse(_viewModel.IsResolvingArchiveDrop);
        Assert.AreEqual(string.Empty, _viewModel.PageError);
    }
}
