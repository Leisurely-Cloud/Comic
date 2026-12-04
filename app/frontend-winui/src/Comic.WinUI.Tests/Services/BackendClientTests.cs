using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Comic.WinUI.Models;
using Comic.WinUI.Services;
using Comic.WinUI.Services.Native;
using Comic.WinUI.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Comic.WinUI.Tests.Services;

[TestClass]
public sealed class BackendClientTests
{
    private string _container = null!;
    private string _storageRoot = null!;

    [TestInitialize]
    public void Initialize()
    {
        _container = Path.Combine(Path.GetTempPath(), "Comic.WinUI.Tests", Guid.NewGuid().ToString("N"));
        _storageRoot = Path.Combine(_container, "library");
        Directory.CreateDirectory(_storageRoot);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_container)) Directory.Delete(_container, true);
    }

    [TestMethod]
    public async Task Settings_CanSwitchManagedStorageRoot()
    {
        var nextStorageRoot = Path.Combine(_container, "next-library");
        using var httpClient = new HttpClient();
        var settings = TestServiceFactory.CreateSettings(Path.Combine(_container, "settings"));
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(new JmComicService(httpClient), library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var reader = TestServiceFactory.CreateReader(library);
        var client = TestServiceFactory.CreateClient(
            new JmComicService(httpClient),
            scheduler,
            library,
            exporter,
            reader,
            settings);

        var result = await client.UpdateSettingsAsync(
            new SettingsUpdateRequest { StorageRoot = nextStorageRoot });

        Assert.AreEqual(Path.GetFullPath(nextStorageRoot), result.StorageRoot);
        Assert.AreEqual(Path.GetFullPath(nextStorageRoot), library.StorageRoot);
        Assert.IsTrue(Directory.Exists(Path.Combine(nextStorageRoot, ".comic_state")));
        Assert.AreEqual(Path.GetFullPath(nextStorageRoot), settings.StorageRoot);
    }

    [TestMethod]
    public async Task Library_ShelfAndTagFiltersApplyBeforePagination()
    {
        var first = Path.Combine(_storageRoot, "A");
        var second = Path.Combine(_storageRoot, "B");
        Directory.CreateDirectory(Path.Combine(first, "001_第一话"));
        Directory.CreateDirectory(Path.Combine(second, "001_第一话"));
        File.WriteAllBytes(Path.Combine(first, "001_第一话", "001.jpg"), [1]);
        File.WriteAllBytes(Path.Combine(second, "001_第一话", "001.jpg"), [1]);
        using var http = new HttpClient(FakeHttpMessageHandler.AlwaysFails());
        using var jm = new JmComicService(http);
        var settings = TestServiceFactory.CreateSettings(Path.Combine(_container, "settings"));
        using var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(jm, library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var client = TestServiceFactory.CreateClient(jm, scheduler, library, exporter, TestServiceFactory.CreateReader(library), settings);
        var shelf = client.LibraryOrganization.SaveShelf(null, "待看");
        client.LibraryOrganization.SetBooks([second], [shelf.Id], ["长篇"]);
        var filtered = await client.GetLibraryAsync(page: 2, pageSize: 1, shelfId: shelf.Id, tag: "长篇");
        Assert.AreEqual(1, filtered.Total);
        Assert.AreEqual(1, filtered.Page);
        Assert.AreEqual(second, filtered.Items.Single().RootDir);
        Assert.AreEqual(0, (await client.GetLibraryAsync(shelfId: shelf.Id, tag: "短篇")).Total);
        Assert.AreEqual(2, (await client.GetLibraryAsync()).Total);
    }

    [TestMethod]
    public async Task Library_ReadingStatusCombinesFiltersBeforePaginationAndCountsOtherMatches()
    {
        var roots = Enumerable.Range(0, 8).Select(index => Path.Combine(_storageRoot, "manga-" + index)).ToArray();
        for (var index = 0; index < roots.Length; index++)
        {
            Directory.CreateDirectory(Path.Combine(roots[index], "001_第一话"));
            File.WriteAllBytes(Path.Combine(roots[index], "001_第一话", "001.jpg"), [1]);
            File.WriteAllText(Path.Combine(roots[index], "元数据.json"), JsonSerializer.Serialize(new
            {
                manga_title = index == 5 ? "其他漫画" : "目标漫画" + index,
                completed = index != 3,
                is_favorite = index != 4,
            }));
        }
        using var http = new HttpClient(FakeHttpMessageHandler.AlwaysFails());
        using var jm = new JmComicService(http);
        var settings = TestServiceFactory.CreateSettings(Path.Combine(_container, "settings"));
        var progress = new ReadingProgressService(settings);
        using var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(jm, library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var client = TestServiceFactory.CreateClient(jm, scheduler, library, exporter,
            TestServiceFactory.CreateReader(library), settings, readingProgress: progress);
        var shelf = client.LibraryOrganization.SaveShelf(null, "阅读计划");
        client.LibraryOrganization.SetBooks(roots.Take(6), [shelf.Id], ["长篇"]);
        client.LibraryOrganization.SetBooks([roots[7]], [shelf.Id], ["短篇"]);
        foreach (var root in roots.Skip(1)) progress.Save(root, "001_第一话", 3);
        Assert.IsTrue(progress.SetReadingStatus(roots[2], ReadingStatus.Read));

        var filtered = await client.GetLibraryAsync(keyword: "目标", page: 9, pageSize: 1,
            completion: LibraryCompletionFilter.Completed, favoritesOnly: true, shelfId: shelf.Id,
            tag: "长篇", readingStatus: ReadingStatus.Reading);

        Assert.AreEqual(1, filtered.Total);
        Assert.AreEqual(1, filtered.Page);
        Assert.AreEqual(roots[1], filtered.Items.Single().RootDir);
        Assert.AreEqual(ReadingStatus.Reading, filtered.Items.Single().ReadingStatus);
        Assert.AreEqual(1, filtered.ToReadCount);
        Assert.AreEqual(1, filtered.ReadingCount);
        Assert.AreEqual(1, filtered.ReadCount);
        Assert.AreEqual(roots[1], filtered.LatestReadingItem?.RootDir);
        var allStatuses = await client.GetLibraryAsync(keyword: "目标", completion: LibraryCompletionFilter.Completed,
            favoritesOnly: true, shelfId: shelf.Id, tag: "长篇");
        Assert.AreEqual(3, allStatuses.Total);
        var readOnly = await client.GetLibraryAsync(keyword: "目标", completion: LibraryCompletionFilter.Completed,
            favoritesOnly: true, shelfId: shelf.Id, tag: "长篇", readingStatus: ReadingStatus.Read);
        Assert.AreEqual(roots[2], readOnly.Items.Single().RootDir);
    }

    [TestMethod]
    public async Task LibraryUpdates_CancelledRequestDoesNotScanLibrary()
    {
        var chapter = Path.Combine(_storageRoot, "123", "1");
        Directory.CreateDirectory(chapter);
        File.WriteAllBytes(Path.Combine(chapter, "001.jpg"), [1]);
        using var http = new HttpClient(FakeHttpMessageHandler.AlwaysFails());
        using var jm = new JmComicService(http);
        var settings = TestServiceFactory.CreateSettings(Path.Combine(_container, "settings"));
        using var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(jm, library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var client = TestServiceFactory.CreateClient(jm, scheduler, library, exporter,
            TestServiceFactory.CreateReader(library), settings);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => client.CheckLibraryUpdatesAsync(cancellation.Token));

        Assert.AreEqual(0, library.IndexedEntryBuildCount, "已取消的检查不应继续扫描书库。");
    }

    [TestMethod]
    public async Task LibraryUpdates_RunsOutsideCallerSynchronizationContext()
    {
        var chapter = Path.Combine(_storageRoot, "123", "1");
        Directory.CreateDirectory(chapter);
        File.WriteAllBytes(Path.Combine(chapter, "001.jpg"), [1]);
        var callerContext = new SynchronizationContext();
        var usedCallerContext = false;
        using var handler = new FakeHttpMessageHandler(request =>
        {
            usedCallerContext |= ReferenceEquals(callerContext, SynchronizationContext.Current);
            return BuildEncryptedResponse(request,
                """{"id":"123","name":"后台检查测试","series":[{"id":"2001","name":"第1话"}]}""");
        });
        using var http = new HttpClient(handler);
        using var jm = new JmComicService(http);
        var settings = TestServiceFactory.CreateSettings(Path.Combine(_container, "settings"));
        using var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(jm, library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var client = TestServiceFactory.CreateClient(jm, scheduler, library, exporter,
            TestServiceFactory.CreateReader(library), settings);
        var previousContext = SynchronizationContext.Current;
        Task<LibraryCheckUpdatesResponse> check;
        try
        {
            SynchronizationContext.SetSynchronizationContext(callerContext);
            check = client.CheckLibraryUpdatesAsync();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        var response = await check;

        Assert.AreEqual(1, response.CheckedCount);
        Assert.AreEqual(0, response.FailedCount);
        Assert.AreEqual(1, handler.RequestedUris.Count);
        Assert.IsFalse(usedCallerContext, "检查流程不能占用调用方的界面上下文。");
    }

    [TestMethod]
    public async Task LibraryUpdates_OnlyFollowedChecksMatchingMangaAndPreservesOtherMarkers()
    {
        CreateJmLibrarySample("123");
        CreateJmLibrarySample("456");
        using var handler = new FakeHttpMessageHandler(request => BuildUpdateResponse(request));
        using var jm = TestServiceFactory.CreateOfflineJmComic(handler);
        var settings = TestServiceFactory.CreateSettings(Path.Combine(_container, "settings"));
        using var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(jm, library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var client = TestServiceFactory.CreateClient(jm, scheduler, library, exporter, TestServiceFactory.CreateReader(library), settings);
        var empty = await client.CheckLibraryUpdatesAsync(onlyFollowed: true, progress: null);
        Assert.AreEqual(0, empty.CheckedCount);
        Assert.AreEqual(0, handler.RequestedUris.Count);
        client.LibraryFollows.SetFollowing("456", "关注漫画", true);

        var scoped = await client.CheckLibraryUpdatesAsync(onlyFollowed: true, progress: null);
        Assert.AreEqual(1, scoped.CheckedCount);
        Assert.IsTrue(scoped.Items.Single().HasUpdate);
        StringAssert.Contains(handler.RequestedUris.Single(), "id=456");

        var all = await client.CheckLibraryUpdatesAsync();
        Assert.AreEqual(2, all.Items.Count(item => item.HasUpdate));
        await client.CheckLibraryUpdatesAsync(onlyFollowed: true, progress: null);
        var marked = await client.GetLibraryAsync(updatesOnly: true);
        CollectionAssert.AreEquivalent(new[] { "123", "456" }, marked.Items.Select(item => item.MangaId).ToArray());
    }

    [TestMethod]
    public async Task UpdateCenter_CancelPreservesLastCompletedResults()
    {
        CreateJmLibrarySample("123");
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new FakeHttpMessageHandler(async (request, token) =>
        {
            if (request.RequestUri!.Query.Contains("id=456", StringComparison.Ordinal))
            {
                secondStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            return BuildUpdateResponse(request);
        });
        using var jm = TestServiceFactory.CreateOfflineJmComic(handler);
        var settings = TestServiceFactory.CreateSettings(Path.Combine(_container, "settings"));
        using var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(jm, library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var client = TestServiceFactory.CreateClient(jm, scheduler, library, exporter, TestServiceFactory.CreateReader(library), settings);
        var viewModel = new UpdateCenterPageViewModel(client);

        await viewModel.CheckUpdatesCommand.ExecuteAsync(null);
        var previous = viewModel.Items.Single();
        CreateJmLibrarySample("456");
        library.InvalidateLibraryCache();

        var checking = viewModel.CheckUpdatesCommand.ExecuteAsync(null);
        try
        {
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(viewModel.IsChecking);
            Assert.AreSame(previous, viewModel.Items.Single());
        }
        finally { viewModel.CheckUpdatesCancelCommand.Execute(null); }
        await checking.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreSame(previous, viewModel.Items.Single());
        Assert.IsFalse(viewModel.IsChecking);
        StringAssert.Contains(viewModel.StatusText, "保留上一次结果");
    }

    private void CreateJmLibrarySample(string id)
    {
        var chapter = Path.Combine(_storageRoot, id, "1");
        Directory.CreateDirectory(chapter);
        File.WriteAllBytes(Path.Combine(chapter, "001.jpg"), [1]);
    }

    private static HttpResponseMessage BuildUpdateResponse(HttpRequestMessage request)
    {
        var id = request.RequestUri!.Query.Contains("id=456", StringComparison.Ordinal) ? "456" : "123";
        return BuildEncryptedResponse(request, $$"""{"id":"{{id}}","name":"作品 {{id}}","series":[{"id":"2001","name":"第1话"},{"id":"2002","name":"第2话"}]}""");
    }

    [TestMethod]
    public async Task Settings_RejectsEmptyStorageRoot()
    {
        using var httpClient = new HttpClient();
        var settings = TestServiceFactory.CreateSettings(Path.Combine(_container, "settings"));
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(new JmComicService(httpClient), library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var reader = TestServiceFactory.CreateReader(library);
        var client = TestServiceFactory.CreateClient(
            new JmComicService(httpClient),
            scheduler,
            library,
            exporter,
            reader,
            settings);

        await Assert.ThrowsExactlyAsync<BackendApiException>(
            () => client.UpdateSettingsAsync(new SettingsUpdateRequest { StorageRoot = "   " }));
    }

    [TestMethod]
    public async Task Settings_SwitchingBetweenExistingLibrariesPreservesBothHistories()
    {
        var nextRoot = Path.Combine(_container, "existing-library");
        foreach (var (root, id) in new[] { (_storageRoot, "old-history"), (nextRoot, "next-history") })
        {
            var state = Path.Combine(root, ".comic_state");
            Directory.CreateDirectory(state);
            File.WriteAllText(Path.Combine(state, "task_history.json"),
                JsonSerializer.Serialize(new[] { new { id, manga_title = id, status = "completed" } }));
        }
        using var http = new HttpClient(FakeHttpMessageHandler.AlwaysFails());
        using var jm = new JmComicService(http);
        var settings = TestServiceFactory.CreateSettings(Path.Combine(_container, "settings"));
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(jm, library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var client = TestServiceFactory.CreateClient(jm, scheduler, library, exporter,
            TestServiceFactory.CreateReader(library), settings);

        await client.UpdateSettingsAsync(new SettingsUpdateRequest { StorageRoot = nextRoot });
        Assert.AreEqual("next-history", (await scheduler.GetDownloadHistoryAsync(1, 20)).Items.Single().Id);
        await client.UpdateSettingsAsync(new SettingsUpdateRequest { StorageRoot = _storageRoot });
        Assert.AreEqual("old-history", (await scheduler.GetDownloadHistoryAsync(1, 20)).Items.Single().Id);
        StringAssert.Contains(File.ReadAllText(Path.Combine(nextRoot, ".comic_state", "task_history.json")), "next-history");
    }

    [TestMethod]
    public async Task Settings_NewLibraryDoesNotInheritOldHistory()
    {
        var state = Path.Combine(_storageRoot, ".comic_state");
        Directory.CreateDirectory(state);
        File.WriteAllText(Path.Combine(state, "task_history.json"),
            """[{"id":"old-history","manga_title":"旧记录","status":"completed"}]""");
        using var http = new HttpClient(FakeHttpMessageHandler.AlwaysFails());
        using var jm = new JmComicService(http);
        var settings = TestServiceFactory.CreateSettings(Path.Combine(_container, "settings"));
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(jm, library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var client = TestServiceFactory.CreateClient(jm, scheduler, library, exporter,
            TestServiceFactory.CreateReader(library), settings);

        await client.UpdateSettingsAsync(new SettingsUpdateRequest { StorageRoot = Path.Combine(_container, "empty-library") });
        Assert.AreEqual(0, (await scheduler.GetDownloadHistoryAsync(1, 20)).Items.Count);
        StringAssert.Contains(File.ReadAllText(Path.Combine(state, "task_history.json")), "old-history");
    }

    [TestMethod]
    public async Task JmLogin_RestoresSavedCredentialAndLogoutClearsIt()
    {
        using var handler = new FakeHttpMessageHandler(async (request, cancellationToken) =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("/login", request.RequestUri?.AbsolutePath);
            var form = await request.Content!.ReadAsStringAsync(cancellationToken);
            StringAssert.Contains(form, "username=tester");
            StringAssert.Contains(form, "password=secret");
            return BuildEncryptedResponse(request, """{"uid":"42","username":"tester","s":"session-token"}""");
        });
        using var jmComic = new JmComicService(new HttpClient(handler));
        var settings = TestServiceFactory.CreateSettings(Path.Combine(_container, "settings"));
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(jmComic, library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var reader = TestServiceFactory.CreateReader(library);
        var credentials = new FakeJmCredentialStore("tester", "secret");
        var client = TestServiceFactory.CreateClient(
            jmComic, scheduler, library, exporter, reader, settings, credentials);

        var state = await client.RestoreJmLoginAsync();

        Assert.IsTrue(state.IsLoggedIn);
        Assert.AreEqual("tester", state.Account?.Username);
        client.LogoutJm();
        Assert.IsFalse(client.GetJmAccountState().IsLoggedIn);
        Assert.IsFalse(credentials.HasCredential);
    }

    [TestMethod]
    public async Task LibraryUpdates_DetectsMissingChapterByOrderInsteadOfOnlyComparingCounts()
    {
        var mangaRoot = Path.Combine(_storageRoot, "1001");
        Directory.CreateDirectory(mangaRoot);
        foreach (var order in new[] { 1, 3, 4 })
        {
            var chapterRoot = Path.Combine(mangaRoot, order.ToString("000"));
            Directory.CreateDirectory(chapterRoot);
            await File.WriteAllBytesAsync(Path.Combine(chapterRoot, "001.jpg"), [1, 2, 3]);
        }
        await File.WriteAllTextAsync(Path.Combine(mangaRoot, "元数据.json"),
            """
            {
              "schema_version": 1,
              "site_key": "jmcomic",
              "site_name": "禁漫天堂",
              "manga_title": "追更测试",
              "manga_url": "https://18comic.vip/album/1001"
            }
            """);

        using var handler = new FakeHttpMessageHandler(request =>
        {
            Assert.AreEqual("/album", request.RequestUri?.AbsolutePath);
            return BuildEncryptedResponse(request,
                """
                {
                  "id": "1001",
                  "name": "追更测试",
                  "author": ["作者"],
                  "series": [
                    { "id": "2001", "name": "第1话" },
                    { "id": "2002", "name": "第2话" },
                    { "id": "2003", "name": "第3话" }
                  ]
                }
                """);
        });
        using var jmComic = new JmComicService(new HttpClient(handler));
        var settings = TestServiceFactory.CreateSettings(Path.Combine(_container, "settings"));
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(jmComic, library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var reader = TestServiceFactory.CreateReader(library);
        var client = TestServiceFactory.CreateClient(jmComic, scheduler, library, exporter, reader, settings);

        var response = await client.CheckLibraryUpdatesAsync();

        Assert.AreEqual(1, response.CheckedCount);
        Assert.AreEqual(0, response.FailedCount);
        Assert.AreEqual(1, response.Items.Count);
        Assert.IsTrue(response.Items[0].HasUpdate);
        Assert.AreEqual(3, response.Items[0].LocalChapterCount);
        Assert.AreEqual(3, response.Items[0].RemoteChapterCount);
        Assert.AreEqual(1, response.Items[0].MissingChapters.Count);
        Assert.AreEqual(2, response.Items[0].MissingChapters[0].Order);
        StringAssert.EndsWith(response.Items[0].MissingChapters[0].Url, "/photo/2002");
    }

    [TestMethod]
    public async Task LibraryQuery_SearchesJmIdFiltersAndSortsByReadingTime()
    {
        var first = Path.Combine(_storageRoot, "100");
        var second = Path.Combine(_storageRoot, "200");
        Directory.CreateDirectory(Path.Combine(first, "1"));
        Directory.CreateDirectory(Path.Combine(second, "1"));
        await File.WriteAllBytesAsync(Path.Combine(first, "1", "001.jpg"), [1]);
        await File.WriteAllBytesAsync(Path.Combine(second, "1", "001.jpg"), [2]);
        await File.WriteAllTextAsync(Path.Combine(first, "元数据.json"),
            """{"manga_title":"甲","manga_url":"https://18comic.vip/album/100","completed":true,"is_favorite":true}""");
        await File.WriteAllTextAsync(Path.Combine(second, "元数据.json"),
            """{"manga_title":"乙","manga_url":"https://18comic.vip/album/200","completed":false}""");
        using var httpClient = new HttpClient();
        var settings = TestServiceFactory.CreateSettings(Path.Combine(_container, "settings-query"));
        var progress = new ReadingProgressService(Path.Combine(_container, "progress-query"));
        progress.Save(second, "1", 0);
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(new JmComicService(httpClient), library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var client = TestServiceFactory.CreateClient(new JmComicService(httpClient), scheduler, library,
            exporter, TestServiceFactory.CreateReader(library), settings, readingProgress: progress);

        var byId = await client.GetLibraryAsync(keyword: "100");
        var favorites = await client.GetLibraryAsync(favoritesOnly: true);
        var incomplete = await client.GetLibraryAsync(completion: LibraryCompletionFilter.Incomplete);
        var recent = await client.GetLibraryAsync(sort: LibrarySort.RecentRead);

        Assert.AreEqual("100", byId.Items.Single().MangaId);
        Assert.AreEqual("甲", favorites.Items.Single().Title);
        Assert.AreEqual("乙", incomplete.Items.Single().Title);
        Assert.AreEqual("乙", recent.Items.First().Title);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DuplicateCleanup_RejectsActiveDownloadWithoutSourceUrl(bool hasMetadata)
    {
        var root = Path.Combine(_storageRoot, "123");
        Directory.CreateDirectory(Path.Combine(root, "1"));
        File.WriteAllBytes(Path.Combine(root, "1", "001.jpg"), [1]);
        if (hasMetadata) File.WriteAllText(Path.Combine(root, "元数据.json"), "{}");
        using var handler = new FakeHttpMessageHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var jm = TestServiceFactory.CreateOfflineJmComic(handler);
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(jm, library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var client = TestServiceFactory.CreateClient(jm, scheduler, library, exporter,
            TestServiceFactory.CreateReader(library), TestServiceFactory.CreateSettings(Path.Combine(_container, "settings")));
        var task = await scheduler.CreateDownloadAsync(new DownloadCreateRequest { Url = "https://18comic.vip/album/123" });

        await Assert.ThrowsExactlyAsync<BackendApiException>(() => client.PreviewDuplicateCleanupAsync(root));
        await Assert.ThrowsExactlyAsync<BackendApiException>(() => client.CleanupDuplicateDirectoriesAsync(root, []));
        Assert.IsTrue(File.Exists(Path.Combine(root, "1", "001.jpg")));
        await scheduler.StopDownloadAsync(task.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (scheduler.HasActiveTaskForManga(root)) await Task.Delay(10, timeout.Token);
    }

    [TestMethod]
    public void DuplicateCleanup_BlocksNewTasksAndReleasesReservationAfterFailure()
    {
        var root = Path.Combine(_storageRoot, "123");
        Directory.CreateDirectory(Path.Combine(root, "1"));
        File.WriteAllBytes(Path.Combine(root, "1", "001.jpg"), [1]);
        using var jm = TestServiceFactory.CreateOfflineJmComic(FakeHttpMessageHandler.AlwaysFails());
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var scheduler = TestServiceFactory.CreateScheduler(jm, library);
        Assert.ThrowsExactly<IOException>(() => scheduler.RunWithIdleManga<int>(root, () =>
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => scheduler.CreateDownloadAsync(
                new DownloadCreateRequest { Url = "https://18comic.vip/album/123" }));
            throw new IOException("模拟校验失败");
        }));
        Assert.AreEqual(42, scheduler.RunWithIdleManga(root, () => 42));
    }

    private static HttpResponseMessage BuildEncryptedResponse(HttpRequestMessage request, string json)
    {
        var timestamp = long.Parse(request.Headers.GetValues("tokenparam").Single().Split(',')[0]);
        var keyText = Convert.ToHexString(MD5.HashData(
            Encoding.UTF8.GetBytes(timestamp + "185Hcomic3PAPP7R"))).ToLowerInvariant();
        using var aes = Aes.Create();
        aes.Key = Encoding.ASCII.GetBytes(keyText);
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        using var encryptor = aes.CreateEncryptor();
        var bytes = Encoding.UTF8.GetBytes(json);
        var encrypted = Convert.ToBase64String(encryptor.TransformFinalBlock(bytes, 0, bytes.Length));
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { code = 200, data = encrypted }),
                Encoding.UTF8,
                "application/json"),
        };
    }

    private sealed class FakeJmCredentialStore(string username, string password) : IJmCredentialStore
    {
        private string _username = username;
        private string _password = password;
        public bool HasCredential => !string.IsNullOrWhiteSpace(_username) && !string.IsNullOrWhiteSpace(_password);
        public bool TrySave(string savedUsername, string savedPassword)
        {
            _username = savedUsername;
            _password = savedPassword;
            return true;
        }
        public bool TryLoad(out string savedUsername, out string savedPassword)
        {
            savedUsername = _username;
            savedPassword = _password;
            return HasCredential;
        }
        public void Clear()
        {
            _username = string.Empty;
            _password = string.Empty;
        }
    }
}
