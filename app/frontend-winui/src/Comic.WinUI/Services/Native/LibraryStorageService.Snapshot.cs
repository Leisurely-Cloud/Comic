using Microsoft.Extensions.Logging;

namespace Comic.WinUI.Services.Native;

public sealed partial class LibraryStorageService
{
    private const int LibrarySnapshotVersion = 1;
    private Lazy<LibrarySnapshot?>? _savedLibrarySnapshot;
    private LibrarySnapshot? _latestLibrarySnapshot;
    private string? _librarySnapshotPath;

    private void ConfigureLibrarySnapshot(string settingsDirectory)
    {
        _librarySnapshotPath = Path.Combine(settingsDirectory, "library-index.json");
        _savedLibrarySnapshot = new(() => AtomicJsonFile.Read<LibrarySnapshot>(_librarySnapshotPath,
            validate: snapshot => snapshot.Version == LibrarySnapshotVersion &&
                IsCanonicalSnapshotPath(snapshot.StorageRoot) &&
                snapshot.Entries is not null && snapshot.Entries.All(IsValidCachedEntry) &&
                snapshot.Entries.Select(entry => entry.RootDirectory).Distinct(StringComparer.OrdinalIgnoreCase).Count() ==
                    snapshot.Entries.Length));
    }

    private LibrarySnapshot? ReadLibrarySnapshot() =>
        Volatile.Read(ref _latestLibrarySnapshot) ?? _savedLibrarySnapshot?.Value;

    internal IReadOnlyList<LibraryEntry>? GetCachedLibraryEntries(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = ReadLibrarySnapshot();
        if (snapshot is null || !SamePath(snapshot.StorageRoot, StorageRoot)) return null;

        var mounted = Volatile.Read(ref _externalRoots).Where(root => !PathsOverlap(root, snapshot.StorageRoot))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entries = new List<LibraryEntry>(snapshot.Entries.Length);
        foreach (var entry in snapshot.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parent = Path.GetDirectoryName(entry.RootDirectory);
            if (entry.ExternalRoot.Length == 0 ? SamePath(parent, snapshot.StorageRoot) :
                mounted.Contains(entry.ExternalRoot) && SamePath(parent, entry.ExternalRoot))
            {
                // Paths in the snapshot can have changed since the last run. Defer cover access to the live scan.
                entries.Add(entry with { CoverUrl = string.Empty, LocalCoverPath = string.Empty });
            }
        }
        return entries;
    }

    private void SaveLibrarySnapshot(LibraryEntry[] entries, LibrarySnapshot? previous)
    {
        if (previous is not null && SamePath(previous.StorageRoot, StorageRoot) && previous.Entries.SequenceEqual(entries)) return;
        var latest = new LibrarySnapshot(LibrarySnapshotVersion, StorageRoot, entries);
        Volatile.Write(ref _latestLibrarySnapshot, latest);
        if (_librarySnapshotPath is null) return;
        try { AtomicJsonFile.Write(_librarySnapshotPath, latest); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "书库索引缓存目前无法写入");
        }
    }

    private static bool IsValidCachedEntry(LibraryEntry entry) =>
        entry is { Title: not null, Author: not null, MangaId: not null, ExternalRoot: not null,
            RootDirectory: not null, SiteName: not null, MangaUrl: not null, LastDownloadedChapterTitle: not null } &&
        IsCanonicalSnapshotPath(entry.RootDirectory) &&
        !string.IsNullOrEmpty(Path.GetDirectoryName(entry.RootDirectory)) &&
        (entry.ExternalRoot.Length == 0 || IsCanonicalSnapshotPath(entry.ExternalRoot));

    private static bool IsCanonicalSnapshotPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return false;
        try { return string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return false; }
    }

    private sealed record LibrarySnapshot(int Version, string StorageRoot, LibraryEntry[] Entries);
}
