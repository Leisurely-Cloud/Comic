using Comic.WinUI.Models;
using Comic.WinUI.Services.Native;

namespace Comic.WinUI.Services;

internal sealed class QuickLibrarySearch(
    BackendClient backend,
    RecentArchiveService archives,
    ReadingProgressService progress)
{
    private const int ResultLimit = 20;

    internal async Task<QuickLibraryMatches> FindAsync(string keyword, CancellationToken cancellationToken, bool snapshotOnly = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        keyword = keyword.Trim();
        LibraryListResponse? library;
        try
        {
            library = await backend.GetLibraryAsync(keyword: keyword, pageSize: ResultLimit,
                sort: LibrarySort.RecentRead, cancellationToken: cancellationToken, snapshotOnly: snapshotOnly,
                includeUnavailable: true);
        }
        catch (BackendApiException)
        {
            library = null;
        }
        cancellationToken.ThrowIfCancellationRequested();

        // Only use the history and progress snapshots. Search must work with detached drives.
        var matchingArchives = archives.GetAll().Where(entry =>
            keyword.Length == 0 || entry.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(entry.FilePath).Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToArray();
        var items = (library?.Items ?? []).Select(ToMatch).Concat(matchingArchives.Select(ToMatch));
        var id = keyword.StartsWith("JM", StringComparison.OrdinalIgnoreCase) ? keyword[2..].Trim() : keyword;
        var exactJmSearch = id.Length > 0 && id.All(char.IsAsciiDigit);
        return new(items.OrderByDescending(item => exactJmSearch && item.MangaId == id)
            .ThenByDescending(item => item.LastReadAt).Take(ResultLimit).ToArray(),
            (library?.Total ?? 0) + matchingArchives.Length, library is null, library?.IsFromSnapshot == true);
    }

    private QuickLibraryMatch ToMatch(LibraryItemDto item) => new(item.RootDir, item.Title, item.MangaId,
        item.ExternalRoot.Length > 0 ? "外部书库" : "书库",
        FormatProgress(progress.Get(item.RootDir), LibraryStorageService.ChapterTitle), item.LastReadAt,
        IsArchive: false, IsAvailable: item.IsAvailable);

    private QuickLibraryMatch ToMatch(RecentArchiveEntry entry)
    {
        var saved = progress.Get(entry.FilePath);
        var lastReadAt = saved is not null && saved.UpdatedAtUtc > entry.LastOpenedAtUtc
            ? saved.UpdatedAtUtc : entry.LastOpenedAtUtc;
        var format = Path.GetExtension(entry.FilePath).Equals(".cbz", StringComparison.OrdinalIgnoreCase) ? "CBZ" : "ZIP";
        return new(entry.FilePath, entry.Title, string.Empty, format,
            FormatProgress(saved, chapter => chapter == "/" ? "根目录" : Path.GetFileName(chapter)), lastReadAt, IsArchive: true);
    }

    private static string FormatProgress(ReadingProgressEntry? entry, Func<string, string> chapterTitle) =>
        entry is null ? string.Empty : $"{chapterTitle(entry.ChapterDirectoryName)} · 第 {(long)entry.PageIndex + 1} 页";
}

internal sealed record QuickLibraryMatch(string Path, string Title, string MangaId, string Source,
    string Progress, DateTimeOffset? LastReadAt, bool IsArchive, bool IsAvailable = true)
{
    public string Subtitle => string.Join(" · ", new[] { Source, IsAvailable ? string.Empty : "暂不可用",
        MangaId.Length > 0 ? $"JM{MangaId}" : string.Empty, Progress }
        .Where(value => value.Length > 0));
}

internal sealed record QuickLibraryMatches(IReadOnlyList<QuickLibraryMatch> Items, int Total, bool LibraryUnavailable, bool HasSnapshot);
