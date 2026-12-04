using System.Diagnostics;
using System.IO.Compression;
using System.Xml.Linq;
using Comic.WinUI.Services.Native;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Comic.WinUI.Tests.Services;

[TestClass]
public sealed class CbzExportServiceTests
{
    public TestContext TestContext { get; set; } = null!;

    private string _container = null!;
    private string _storageRoot = null!;
    private string _mangaRoot = null!;
    private string _chapterRoot = null!;

    [TestInitialize]
    public void Initialize()
    {
        _container = Path.Combine(Path.GetTempPath(), "Comic.WinUI.Tests", Guid.NewGuid().ToString("N"));
        _storageRoot = Path.Combine(_container, "library");
        _mangaRoot = Path.Combine(_storageRoot, "测试漫画");
        _chapterRoot = Path.Combine(_mangaRoot, "001_第一话");
        Directory.CreateDirectory(_chapterRoot);
        File.WriteAllBytes(Path.Combine(_chapterRoot, "001.jpg"), [1, 2, 3, 4]);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_container)) Directory.Delete(_container, true);
    }

    [TestMethod]
    public async Task ExportCbz_ReportsCompletionAndWritesComicInfo()
    {
        File.WriteAllText(
            Path.Combine(_mangaRoot, "元数据.json"),
            """{"manga_title":"测试漫画","manga_url":"https://18comic.vip/album/100"}""");
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var service = TestServiceFactory.CreateExporter(library);

        var response = await service.ExportCbzAsync(_mangaRoot);
        Comic.WinUI.Models.ExportCbzProgress progress;
        var timeout = Stopwatch.StartNew();
        do
        {
            await Task.Delay(20);
            progress = await service.GetExportProgressAsync(response.TaskId);
            Assert.IsTrue(timeout.Elapsed < TimeSpan.FromSeconds(60), "CBZ export did not finish within 60 seconds.");
        }
        while (progress.Status == "running");

        Assert.AreEqual("completed", progress.Status);
        Assert.AreEqual(1, progress.TotalChapters);
        Assert.AreEqual(1, progress.CurrentIndex);
        Assert.AreEqual(1, progress.ExportedCount);
        Assert.AreEqual(Path.Combine(_storageRoot, "测试漫画_CBZ"), progress.ExportDir);
        Assert.AreEqual(0, progress.SkippedChapters.Count);

        var archivePath = Path.Combine(progress.ExportDir, "001_第一话.cbz");
        Assert.IsTrue(File.Exists(archivePath));
        Assert.IsFalse(File.Exists(archivePath + ".tmp"));
        using var archive = ZipFile.OpenRead(archivePath);
        Assert.IsNotNull(archive.GetEntry("001.jpg"));
        var comicInfoEntry = archive.GetEntry("ComicInfo.xml");
        Assert.IsNotNull(comicInfoEntry);
        using var reader = new StreamReader(comicInfoEntry.Open());
        var comicInfo = XDocument.Parse(await reader.ReadToEndAsync());
        Assert.AreEqual("测试漫画", comicInfo.Root?.Element("Series")?.Value);
        Assert.AreEqual("第一话", comicInfo.Root?.Element("Title")?.Value);
        Assert.AreEqual("1", comicInfo.Root?.Element("PageCount")?.Value);
    }

    [TestMethod]
    public async Task BatchExport_ProducesWholeBookAndContinuesAfterMissingOrExistingTargets()
    {
        File.WriteAllText(Path.Combine(_mangaRoot, "元数据.json"),
            """{"manga_title":"同名漫画","manga_url":"https://18comic.vip/album/100"}""");
        var anotherChapter = Path.Combine(_mangaRoot, "002_第二话");
        Directory.CreateDirectory(anotherChapter);
        File.WriteAllBytes(Path.Combine(anotherChapter, "001.jpg"), [5, 6, 7]);

        var externalRoot = Path.Combine(_container, "external");
        var externalBook = Path.Combine(externalRoot, "同名作品另一部");
        var externalChapter = Path.Combine(externalBook, "01");
        Directory.CreateDirectory(externalChapter);
        File.WriteAllBytes(Path.Combine(externalChapter, "001.png"), [8, 9]);
        File.WriteAllText(Path.Combine(externalBook, "元数据.json"),
            """{"manga_title":"同名漫画","manga_url":"https://18comic.vip/album/101"}""");

        var output = Path.Combine(_container, "output");
        Directory.CreateDirectory(output);
        var prior = Path.Combine(output, "JM100 - 同名漫画.cbz");
        File.WriteAllBytes(prior, [11, 12, 13]);
        using var library = TestServiceFactory.CreateLibrary(_storageRoot);
        library.MountExternalFolder(externalRoot);
        using var exporter = TestServiceFactory.CreateExporter(library);

        var missing = Path.Combine(_storageRoot, "已移动");
        var request = await exporter.ExportBatchCbzAsync([_mangaRoot, missing, externalBook], output);
        var status = await WaitUntilFinishedAsync(exporter, request.TaskId);
        Assert.AreEqual("completed", status.Status);
        Assert.AreEqual(3, status.ProcessedBooks);
        Assert.AreEqual(1, status.ExportedCount);
        Assert.AreEqual(1, status.SkippedExistingCount);
        Assert.AreEqual("已移动", status.FailedBooks.Single().Title);
        CollectionAssert.AreEqual(new byte[] { 11, 12, 13 }, File.ReadAllBytes(prior));

        var fromExternal = Path.Combine(output, "JM101 - 同名漫画.cbz");
        using (var cbz = ZipFile.OpenRead(fromExternal))
            Assert.IsNotNull(cbz.GetEntry("01/001.png"));
        Assert.AreEqual(0, Directory.GetFiles(externalBook, "*.cbz", SearchOption.AllDirectories).Length);

        var anotherOutput = Path.Combine(_container, "clean-output");
        Directory.CreateDirectory(anotherOutput);
        request = await exporter.ExportBatchCbzAsync([_mangaRoot, _mangaRoot], anotherOutput);
        status = await WaitUntilFinishedAsync(exporter, request.TaskId);
        Assert.AreEqual(1, status.TotalBooks);
        var exported = Directory.GetFiles(anotherOutput, "*.cbz").Single();
        using (var cbz = ZipFile.OpenRead(exported))
        {
            CollectionAssert.AreEqual(new[] { "001_第一话/001.jpg", "002_第二话/001.jpg", "ComicInfo.xml" },
                cbz.Entries.Select(entry => entry.FullName).ToArray());
            using var metadata = cbz.GetEntry("ComicInfo.xml")!.Open();
            var info = XDocument.Load(metadata);
            Assert.AreEqual("2", info.Root?.Element("PageCount")?.Value);
            Assert.AreEqual("2", info.Root?.Element("Count")?.Value);
        }

        var reader = new ArchiveReaderService();
        var chapters = await reader.OpenAsync(exported);
        try
        {
            Assert.AreEqual(2, chapters.Chapters.Count);
            var pages = await reader.GetChapterImagesAsync(exported, chapters.Chapters[1].DirName);
            CollectionAssert.AreEqual(new byte[] { 5, 6, 7 }, await reader.GetImageBytesAsync(pages.Images.Single()));
        }
        finally { reader.Close(exported); }
    }

    [TestMethod]
    public async Task BatchExport_RejectsOutputWithinSourcesOrAnExternalMount()
    {
        var external = Path.Combine(_container, "external");
        Directory.CreateDirectory(external);
        using var library = TestServiceFactory.CreateLibrary(_storageRoot);
        library.MountExternalFolder(external);
        using var exporter = TestServiceFactory.CreateExporter(library);

        foreach (var output in new[] { _mangaRoot, _chapterRoot, external })
        {
            var request = await exporter.ExportBatchCbzAsync([_mangaRoot], output);
            var status = await WaitUntilFinishedAsync(exporter, request.TaskId);
            Assert.AreEqual("failed", status.Status);
            Assert.AreEqual(0, status.ExportedCount);
            Assert.AreEqual(0, Directory.GetFiles(output, "*.cbz", SearchOption.AllDirectories).Length);
        }
    }

    [TestMethod]
    public async Task BatchExport_CancelsCurrentBookAndKeepsAlreadyCommittedArchives()
    {
        var largeRoot = Path.Combine(_storageRoot, "长篇");
        var chapter = Path.Combine(largeRoot, "001");
        Directory.CreateDirectory(chapter);
        var page = new byte[4096];
        for (var i = 0; i < 1600; i++) File.WriteAllBytes(Path.Combine(chapter, $"{i:D4}.jpg"), page);
        var output = Path.Combine(_container, "batch-output");
        Directory.CreateDirectory(output);
        using var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var request = await exporter.ExportBatchCbzAsync([_mangaRoot, largeRoot], output);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var status = await exporter.GetExportProgressAsync(request.TaskId, timeout.Token);
        while (status.Status == "running" && (status.CurrentPage == 0 || status.ProcessedBooks == 0))
        {
            await Task.Delay(5, timeout.Token);
            status = await exporter.GetExportProgressAsync(request.TaskId, timeout.Token);
        }

        Assert.IsTrue(await exporter.CancelExportAsync(request.TaskId, timeout.Token));
        status = await WaitUntilFinishedAsync(exporter, request.TaskId);
        Assert.AreEqual("cancelled", status.Status);
        Assert.AreEqual(1, status.ExportedCount);
        CollectionAssert.AreEqual(new[] { "测试漫画.cbz" }, Directory.GetFiles(output, "*.cbz").Select(Path.GetFileName).ToArray());
        Assert.AreEqual(0, Directory.GetFiles(output, "*.tmp").Length);
    }

    [TestMethod]
    public async Task ExportCbz_LargeImagePayloadsRoundTripWithoutChanges()
    {
        // 固定随机数据模拟已压缩图片，校验打包字节并记录本机耗时；不设依赖机器速度的断言。
        var random = new Random(20261019);
        var images = new Dictionary<string, byte[]>();
        var extensions = new[] { ".jpg", ".png", ".webp", ".gif" };
        for (var index = 0; index < 24; index++)
        {
            var bytes = new byte[256 * 1024];
            random.NextBytes(bytes);
            var name = $"{index + 2:000}{extensions[index % extensions.Length]}";
            images.Add(name, bytes);
            File.WriteAllBytes(Path.Combine(_chapterRoot, name), bytes);
        }
        using var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var service = TestServiceFactory.CreateExporter(library);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var timer = Stopwatch.StartNew();
            var response = await service.ExportCbzAsync(_mangaRoot);
            var progress = await WaitUntilFinishedAsync(service, response.TaskId);
            timer.Stop();
            Assert.AreEqual("completed", progress.Status);
            var archivePath = Path.Combine(progress.ExportDir, "001_第一话.cbz");
            TestContext.WriteLine($"合成图片样本 6 MiB，第 {attempt} 次导出 {timer.Elapsed.TotalMilliseconds:F1} ms，CBZ {new FileInfo(archivePath).Length} 字节。");

            using var archive = ZipFile.OpenRead(archivePath);
            Assert.AreEqual(images.Count + 2, archive.Entries.Count);
            foreach (var (name, expected) in images)
            {
                var entry = archive.GetEntry(name);
                Assert.IsNotNull(entry);
                await using var source = entry.Open();
                using var restored = new MemoryStream();
                await source.CopyToAsync(restored);
                CollectionAssert.AreEqual(expected, restored.ToArray(), $"{name} 打包后字节必须保持一致。");
            }
        }
    }

    [TestMethod]
    public async Task ExportCbz_BitmapPayloadStillCompressesAndRoundTrips()
    {
        var payload = new byte[64 * 1024];
        Array.Fill(payload, (byte)42);
        File.WriteAllBytes(Path.Combine(_chapterRoot, "002.BMP"), payload);
        using var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var service = TestServiceFactory.CreateExporter(library);

        var response = await service.ExportCbzAsync(_mangaRoot);
        var progress = await WaitUntilFinishedAsync(service, response.TaskId);

        Assert.AreEqual("completed", progress.Status);
        using var archive = ZipFile.OpenRead(Path.Combine(progress.ExportDir, "001_第一话.cbz"));
        var entry = archive.GetEntry("002.BMP");
        Assert.IsNotNull(entry);
        Assert.IsLessThan(entry.Length, entry.CompressedLength, "可压缩的 BMP 仍应缩小包体。");
        await using var source = entry.Open();
        using var restored = new MemoryStream();
        await source.CopyToAsync(restored);
        CollectionAssert.AreEqual(payload, restored.ToArray());
    }

    [TestMethod]
    public async Task ExportCbz_UsesMetadataTitleForNumericJmChapterDirectory()
    {
        var jmRoot = Path.Combine(_storageRoot, "200");
        var jmChapter = Path.Combine(jmRoot, "1");
        Directory.CreateDirectory(jmChapter);
        File.WriteAllBytes(Path.Combine(jmChapter, "00001.jpg"), [1, 2, 3]);
        File.WriteAllText(
            Path.Combine(jmRoot, "元数据.json"),
            """{"manga_title":"JM 导出测试","manga_url":"https://18comic.vip/album/200","downloaded_chapters":[{"order":1,"dir_name":"1","title":"第1话 正式标题","image_count":1}]}""");
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var service = TestServiceFactory.CreateExporter(library);

        var response = await service.ExportCbzAsync(jmRoot);
        var progress = await WaitUntilFinishedAsync(service, response.TaskId);

        Assert.AreEqual("completed", progress.Status);
        Assert.AreEqual("第1话 正式标题", progress.CurrentChapter);
        var archivePath = Path.Combine(progress.ExportDir, "1.cbz");
        using var archive = ZipFile.OpenRead(archivePath);
        var comicInfoEntry = archive.GetEntry("ComicInfo.xml");
        Assert.IsNotNull(comicInfoEntry);
        using var reader = new StreamReader(comicInfoEntry.Open());
        var comicInfo = XDocument.Parse(await reader.ReadToEndAsync());
        Assert.AreEqual("第1话 正式标题", comicInfo.Root?.Element("Title")?.Value);
    }

    [TestMethod]
    public async Task CancelExport_StopsMidRunAndKeepsAlreadyWrittenArchives()
    {
        // 章节要足够多,确保观察到"已开始"之后仍有大量剩余工作可以被取消。
        CreateBulkChapters(count: 150, imageBytes: 48 * 1024);
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var service = TestServiceFactory.CreateExporter(library);

        var response = await service.ExportCbzAsync(_mangaRoot);

        // 等到导出确实跑起来(至少完成一章)再取消,避免在启动前就取消导致测试失去意义。
        var timeout = Stopwatch.StartNew();
        Comic.WinUI.Models.ExportCbzProgress progress;
        do
        {
            await Task.Delay(5);
            progress = await service.GetExportProgressAsync(response.TaskId);
            Assert.IsTrue(timeout.Elapsed < TimeSpan.FromSeconds(60), "导出未在 60 秒内开始。");
        }
        while (progress.Status == "running" && progress.CurrentIndex < 1);

        Assert.AreEqual("running", progress.Status, "导出应当还在进行,否则章节量不足以覆盖取消路径。");
        Assert.IsTrue(await service.CancelExportAsync(response.TaskId), "对运行中的任务取消应当成功。");

        timeout.Restart();
        do
        {
            await Task.Delay(10);
            progress = await service.GetExportProgressAsync(response.TaskId);
            Assert.IsTrue(timeout.Elapsed < TimeSpan.FromSeconds(60), "导出取消后未在 60 秒内收尾。");
        }
        while (progress.Status == "running");

        Assert.AreEqual("cancelled", progress.Status);
        Assert.IsTrue(
            progress.CurrentIndex < progress.TotalChapters,
            $"取消应当发生在全部完成之前,实际 {progress.CurrentIndex}/{progress.TotalChapters}。");

        // 已经写完的 CBZ 要保留,半成品 .tmp 要清掉。
        Assert.IsTrue(Directory.Exists(progress.ExportDir));
        Assert.IsTrue(Directory.GetFiles(progress.ExportDir, "*.cbz").Length > 0, "已完成的章节包应当保留。");
        Assert.AreEqual(0, Directory.GetFiles(progress.ExportDir, "*.tmp").Length, "不应残留 .tmp 半成品。");
    }

    [TestMethod]
    public async Task CancelExport_ReturnsFalseForUnknownTask()
    {
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var service = TestServiceFactory.CreateExporter(library);

        Assert.IsFalse(await service.CancelExportAsync("not-a-real-task"));
    }

    [TestMethod]
    public async Task CancelExport_ReturnsFalseOnceExportFinished()
    {
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var service = TestServiceFactory.CreateExporter(library);

        var response = await service.ExportCbzAsync(_mangaRoot);
        await WaitUntilFinishedAsync(service, response.TaskId);

        Assert.IsFalse(await service.CancelExportAsync(response.TaskId), "已结束的任务不应再被取消。");
    }

    [TestMethod]
    public async Task ExportCbz_PrunesFinishedTaskWhenNextExportStarts()
    {
        // 已结束的任务必须被清掉,否则 _exports 会随会话无界增长。
        var library = TestServiceFactory.CreateLibrary(_storageRoot);
        using var service = TestServiceFactory.CreateExporter(library);

        var first = await service.ExportCbzAsync(_mangaRoot);
        var firstProgress = await WaitUntilFinishedAsync(service, first.TaskId);
        Assert.AreEqual("completed", firstProgress.Status);

        var second = await service.ExportCbzAsync(_mangaRoot);
        await WaitUntilFinishedAsync(service, second.TaskId);

        Assert.ThrowsExactly<KeyNotFoundException>(
            () => service.GetExportProgressAsync(first.TaskId).GetAwaiter().GetResult(),
            "上一个已结束的导出任务应当已被清理。");
    }

    private static async Task<Comic.WinUI.Models.ExportCbzProgress> WaitUntilFinishedAsync(
        CbzExportService service,
        string taskId)
    {
        var timeout = Stopwatch.StartNew();
        Comic.WinUI.Models.ExportCbzProgress progress;
        do
        {
            await Task.Delay(10);
            progress = await service.GetExportProgressAsync(taskId);
            Assert.IsTrue(timeout.Elapsed < TimeSpan.FromSeconds(60), "导出未在 60 秒内结束。");
        }
        while (progress.Status == "running");
        return progress;
    }

    /// <summary>批量造章节，使用固定随机字节模拟已压缩图片，并保留可观测的取消窗口。</summary>
    private void CreateBulkChapters(int count, int imageBytes)
    {
        var random = new Random(20260819);
        var payload = new byte[imageBytes];
        for (var index = 2; index <= count; index++)
        {
            var chapter = Path.Combine(_mangaRoot, $"{index:000}_第{index}话");
            Directory.CreateDirectory(chapter);
            random.NextBytes(payload);
            File.WriteAllBytes(Path.Combine(chapter, "001.jpg"), payload);
        }
    }
}
