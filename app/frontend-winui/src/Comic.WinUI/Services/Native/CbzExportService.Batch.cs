using Comic.WinUI.Models;
using Microsoft.Extensions.Logging;

namespace Comic.WinUI.Services.Native;

public sealed partial class CbzExportService
{
    internal Task<ExportCbzResponse> ExportBatchCbzAsync(
        IReadOnlyList<string> roots, string destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var selected = roots.Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selected.Length == 0) throw new ArgumentException("请先勾选要导出的漫画。", nameof(roots));

        return StartExport(new ExportCbzProgress { TotalBooks = selected.Length },
            (state, token) => ProcessBatchExportAsync(state, selected, destination, token));
    }

    private async Task ProcessBatchExportAsync(
        ExportTaskState state, string[] roots, string destination, CancellationToken cancellationToken)
    {
        try
        {
            var output = ResolveBatchDestination(roots, destination, cancellationToken);
            lock (state.Gate) state.Progress.ExportDir = output;

            foreach (var root in roots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var title = Path.GetFileName(root);
                lock (state.Gate)
                {
                    state.Progress.MangaTitle = title;
                    state.Progress.CurrentPage = 0;
                    state.Progress.TotalPages = 0;
                }

                try
                {
                    var resolved = _library.ResolveReadableLibraryRoot(root);
                    var metadata = _library.LoadReadableLibraryMetadata(resolved, skipLinks: true);
                    if (!string.IsNullOrWhiteSpace(metadata?.MangaTitle)) title = metadata.MangaTitle;
                    var saved = await ExportWholeBookAsync(state, resolved, output, title, metadata?.MangaUrl, cancellationToken);
                    lock (state.Gate)
                    {
                        if (saved) state.Progress.ExportedCount++;
                        else state.Progress.SkippedExistingCount++;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "整本 CBZ 导出失败: {RootDirectory}", root);
                    lock (state.Gate) state.Progress.FailedBooks.Add(new(title, ex.Message));
                }

                lock (state.Gate)
                {
                    state.Progress.ProcessedBooks++;
                    state.Progress.CurrentPage = 0;
                    state.Progress.TotalPages = 0;
                }
            }

            lock (state.Gate) state.Progress.Status = "completed";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (state.Gate) state.Progress.Status = "cancelled";
        }
        catch (Exception ex)
        {
            lock (state.Gate)
            {
                state.Progress.Error = ex.Message;
                state.Progress.Status = "failed";
            }
        }
    }

    private string ResolveBatchDestination(string[] roots, string destination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = ResolvePhysicalDirectory(destination);
        if (_library.FindExternalRoot(output) is not null ||
            _library.GetExternalFolders().Any(folder => LibraryStorageService.SamePath(output, folder.Path)))
            throw new InvalidOperationException("请选择外部书库之外的输出目录。");

        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            var relative = Path.GetRelativePath(ResolvePhysicalDirectory(root), output);
            if (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !Path.IsPathRooted(relative))
                throw new InvalidOperationException("输出目录不能是所选漫画的目录或其子目录。");
        }

        return output;
    }

    private static string ResolvePhysicalDirectory(string path)
    {
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException("导出目录不存在或已不可访问。");

        var directory = new DirectoryInfo(Path.GetFullPath(path));
        var names = new Stack<string>();
        for (var parent = directory; parent.Parent is not null; parent = parent.Parent)
            names.Push(parent.Name);

        var resolved = directory.Root.FullName;
        foreach (var name in names)
            resolved = LibraryStorageService.ResolveExistingDirectoryPath(Path.Combine(resolved, name));
        return resolved;
    }

    private async Task<bool> ExportWholeBookAsync(
        ExportTaskState state, string root, string output, string title, string? mangaUrl, CancellationToken cancellationToken)
    {
        var simplifiedTitle = ChineseTextConverter.ToSimplified(title);
        var mangaId = JmComicService.ParseMangaId(mangaUrl ?? string.Empty).MangaId
            ?? JmComicService.ParseMangaId(Path.GetFileName(root)).MangaId;
        var stem = mangaId is { } id ? $"JM{id} - {simplifiedTitle}" : Path.GetFileName(root);
        var archivePath = Path.Combine(output, JmComicService.SanitizeFileName(stem) + ".cbz");
        lock (state.Gate) state.Progress.MangaTitle = title;
        if (File.Exists(archivePath)) return false;

        var chapters = _library.EnumerateChapterContents(root, skipLinks: true)
            .ToDictionary(chapter => chapter.Directory.FullName, StringComparer.OrdinalIgnoreCase);
        if (chapters.Count == 0) throw new InvalidOperationException("当前漫画没有可导出的章节图片。");

        var images = new List<ArchiveImage>();
        foreach (var directory in _library.OrderChapterDirectories(chapters.Values.Select(chapter => chapter.Directory)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var image in chapters[directory.FullName].Images)
                images.Add(new(image, $"{directory.Name}/{Path.GetFileName(image)}"));
        }

        lock (state.Gate) state.Progress.TotalPages = images.Count;
        return await WriteArchiveAsync(archivePath, images,
            CreateComicInfo(simplifiedTitle, simplifiedTitle, chapters.Count, images.Count, mangaUrl ?? string.Empty),
            overwrite: false, onPageWritten: page =>
            {
                lock (state.Gate) state.Progress.CurrentPage = page;
            }, cancellationToken);
    }
}
