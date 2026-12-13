using Comic.WinUI.Models;
using Comic.WinUI.Services;
using Comic.WinUI.Services.Native;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Windows.Graphics.Imaging;

namespace Comic.WinUI.Tests.Services;

[TestClass]
public sealed class ExternalLibraryFolderTests
{
    private string _directory = null!;
    private ApplicationSettingsService _settings = null!;
    private string _managed = null!;
    private string _external = null!;

    [TestInitialize]
    public void Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ComicExternalLibraryTests", Guid.NewGuid().ToString("N"));
        _settings = new ApplicationSettingsService(Path.Combine(_directory, "settings"));
        _managed = Path.Combine(_directory, "downloads");
        _external = Path.Combine(_directory, "old-library");
        _settings.UpdateStorageRoot(_managed);
        Directory.CreateDirectory(_external);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, recursive: true);

    [TestMethod]
    public void MountedSnapshot_RetainsDetachedTitlesThenReconcilesOnReconnect()
    {
        var (book, _) = MakeBook(_external, "123456");
        using (var library = new LibraryStorageService(_settings))
        {
            library.MountExternalFolder(_external);
            Assert.IsTrue(library.EnumerateLibraryEntries().Single().IsAvailable);
        }
        var detached = _external + "-detached";
        Directory.Move(_external, detached);

        using var restarted = new LibraryStorageService(_settings);
        Assert.AreEqual(book, restarted.GetCachedLibraryEntries(CancellationToken.None)?.Single().RootDirectory);
        Assert.AreEqual(0, restarted.EnumerateLibraryEntries().Count);
        var offline = restarted.EnumerateLibraryEntries(includeUnavailable: true).Single();
        Assert.IsFalse(offline.IsAvailable);
        Assert.AreEqual(book, offline.RootDirectory);
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => restarted.ResolveReadableLibraryRoot(book));

        Directory.Move(detached, _external);
        Assert.IsTrue(restarted.EnumerateLibraryEntries(includeUnavailable: true).Single().IsAvailable);
        restarted.UnmountExternalFolder(_external);
        Assert.AreEqual(0, restarted.GetCachedLibraryEntries(CancellationToken.None)?.Count);
        Assert.AreEqual(0, restarted.EnumerateLibraryEntries(includeUnavailable: true).Count);
    }

    [TestMethod]
    public async Task Mount_IndexesAndReadsInPlaceAcrossRestart_WithoutAllowingMutations()
    {
        var (book, image) = MakeBook(_external, "123456");
        var metadata = Path.Combine(book, "元数据.json");
        var original = """{"manga_title":"外部漫画","cover_url":"C:\\outside\\other.png"}""";
        File.WriteAllText(metadata, original);
        using (var library = new LibraryStorageService(_settings))
        {
            library.MountExternalFolder(_external);
            var entry = library.EnumerateLibraryEntries().Single();
            Assert.AreEqual(book, entry.RootDirectory);
            Assert.AreEqual(_external, entry.ExternalRoot);
            Assert.AreEqual(image, entry.CoverUrl);

            var reader = new ReaderService(library);
            Assert.AreEqual("外部漫画", (await reader.GetReaderChaptersAsync(book)).MangaTitle);
            Assert.AreEqual(image, (await reader.GetChapterImagesAsync(book, "001")).Images.Single());
            CollectionAssert.AreEqual(File.ReadAllBytes(image), await reader.GetImageBytesAsync(image));
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => library.ToggleFavorite(book));
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => library.DeleteManga(book));
            Assert.AreEqual(original, File.ReadAllText(metadata));
        }

        using var restarted = new LibraryStorageService(new ApplicationSettingsService(_settings.SettingsDirectory));
        Assert.AreEqual(_external, restarted.GetExternalFolders().Single().Path);
        restarted.UnmountExternalFolder(_external + Path.DirectorySeparatorChar);
        Assert.IsEmpty(restarted.EnumerateLibraryEntries());
        Assert.IsTrue(File.Exists(image));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => restarted.ResolveReaderImage(image));
    }

    [TestMethod]
    public void UnavailableMountDoesNotInterruptManagedBooks_AndReconnectsOnQuery()
    {
        MakeBook(_managed, "654321");
        MakeBook(_external, "123456");
        using var library = new LibraryStorageService(_settings);
        library.MountExternalFolder(_external);
        Assert.HasCount(2, library.EnumerateLibraryEntries());
        var disconnected = Path.Combine(_directory, "disconnected");
        Directory.Move(_external, disconnected);

        Assert.HasCount(1, library.EnumerateLibraryEntries());
        Assert.IsFalse(library.GetExternalFolders().Single().IsAvailable);

        Directory.Move(disconnected, _external);
        Assert.HasCount(2, library.EnumerateLibraryEntries());
        Assert.IsTrue(library.GetExternalFolders().Single().IsAvailable);
    }

    [TestMethod]
    public void OverlappingFoldersCannotBecomeManagedOrMounted()
    {
        using var library = new LibraryStorageService(_settings);
        Assert.ThrowsExactly<IOException>(() => library.MountExternalFolder(_directory));
        library.MountExternalFolder(_external);
        var child = Directory.CreateDirectory(Path.Combine(_external, "sub")).FullName;
        Assert.ThrowsExactly<InvalidOperationException>(() => library.MountExternalFolder(child));
        var newDownloadFolder = Path.Combine(child, "downloads");
        Assert.ThrowsExactly<InvalidOperationException>(() => library.SwitchStorageRoot(newDownloadFolder));
        Assert.IsFalse(Directory.Exists(newDownloadFolder));
        Assert.AreEqual(_managed, library.StorageRoot);
    }

    [TestMethod]
    public async Task CoverCache_ScalesAndReusesThumbnailThenGeneratesNewVersion()
    {
        var (_, cover) = MakeBook(_external, "123456");
        using var library = new LibraryStorageService(_settings);
        library.MountExternalFolder(_external);
        using var cache = new LibraryCoverCache(_settings, library);

        var path = await cache.GetThumbnailAsync(cover, string.Empty, CancellationToken.None);
        Assert.IsNotNull(path);
        Assert.StartsWith(Path.Combine(_settings.SettingsDirectory, "cover-cache"), path);
        Assert.AreEqual(path, await cache.GetThumbnailAsync(cover, string.Empty, CancellationToken.None));
        await using (var file = File.OpenRead(path))
        {
            using var stream = file.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            Assert.AreEqual(384u, decoder.PixelWidth);
            Assert.AreEqual(192u, decoder.PixelHeight);
        }

        File.SetLastWriteTimeUtc(cover, File.GetLastWriteTimeUtc(cover).AddMinutes(-10));
        var refreshed = await cache.GetThumbnailAsync(cover, string.Empty, CancellationToken.None);
        Assert.IsNotNull(refreshed);
        Assert.AreNotEqual(path, refreshed);
    }

    [TestMethod]
    public async Task LibrarySearch_AcceptsJmPrefixAndRanksExactIdBeforePartialMatches()
    {
        var (exact, _) = MakeBook(_external, "123456");
        MakeBook(_managed, "1234567");
        using var library = new LibraryStorageService(_settings);
        library.MountExternalFolder(_external);
        using var jm = TestServiceFactory.CreateOfflineJmComic(FakeHttpMessageHandler.AlwaysFails());
        using var scheduler = TestServiceFactory.CreateScheduler(jm, library);
        using var exporter = TestServiceFactory.CreateExporter(library);
        var client = TestServiceFactory.CreateClient(jm, scheduler, library, exporter, new ReaderService(library), _settings);

        var result = await client.GetLibraryAsync(keyword: "JM 123456", pageSize: 1, sort: LibrarySort.RecentRead);

        Assert.AreEqual(2, result.Total);
        Assert.AreEqual(exact, result.Items.Single().RootDir);
    }

    private static (string Book, string Image) MakeBook(string library, string name)
    {
        var book = Path.Combine(library, name);
        var chapter = Directory.CreateDirectory(Path.Combine(book, "001")).FullName;
        var path = Path.Combine(chapter, "001.bmp");
        const int width = 800;
        const int height = 400;
        const int bytes = width * height * 3;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write((ushort)0x4D42);
        writer.Write(bytes + 54);
        writer.Write(0);
        writer.Write(54);
        writer.Write(40);
        writer.Write(width);
        writer.Write(height);
        writer.Write((ushort)1);
        writer.Write((ushort)24);
        writer.Write(new byte[24 + bytes]);
        return (book, path);
    }
}
