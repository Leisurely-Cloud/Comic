using Comic.WinUI.Models;
using Microsoft.Extensions.Logging;

namespace Comic.WinUI.Services.Native;

public sealed partial class LibraryStorageService
{
    private readonly ApplicationSettingsService? _storagePreferences;
    private readonly Dictionary<string, LibraryDirectoryIndex> _externalIndexes = new(StringComparer.OrdinalIgnoreCase);
    private string[] _externalRoots = [];

    internal IReadOnlyList<ExternalLibraryFolder> GetExternalFolders() =>
        Volatile.Read(ref _externalRoots)
            .Select(path => new ExternalLibraryFolder(path, IsExternalRootAvailable(path)))
            .ToArray();

    internal void MountExternalFolder(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("请选择完整的书库目录。");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        lock (_libraryCacheLock)
        {
            if (!IsExternalRootAvailable(root))
                throw new IOException("无法挂载此目录。请选择可读取的普通文件夹，避免使用链接或与下载目录重叠的位置。");
            if (_externalRoots.Any(mounted => PathsOverlap(mounted, root)))
                throw new InvalidOperationException("此目录已经挂载，或与已挂载的目录重叠。");

            SaveExternalRoots([.. _externalRoots, root]);
        }
    }

    internal void UnmountExternalFolder(string path)
    {
        lock (_libraryCacheLock)
        {
            var existing = _externalRoots.FirstOrDefault(root => SamePath(root, path));
            if (existing is null) return;

            SaveExternalRoots(_externalRoots.Where(root => root != existing).ToArray());
            RemoveExternalIndex(existing);
        }
    }

    private void SaveExternalRoots(string[] roots)
    {
        _storagePreferences?.UpdateExternalLibraryRoots(roots);
        Volatile.Write(ref _externalRoots, roots);
    }

    private static string[] ReadExternalRoots(IEnumerable<string> entries)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in entries)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) continue;
            try { paths.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))); }
            catch (ArgumentException) { }
        }
        return paths.ToArray();
    }

    private static bool PathsOverlap(string first, string second) =>
        SamePath(first, second) || IsDirectoryInside(first, second) || IsDirectoryInside(second, first);

    private static bool IsWithoutReparsePoints(string path)
    {
        var current = Path.GetFullPath(path);
        while (true)
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current)) is not { Length: > 0 } parent)
                return true;
            current = parent;
        }
    }

    private bool IsExternalRootAvailable(string root)
    {
        try
        {
            return !PathsOverlap(root, StorageRoot) && Directory.Exists(root) && IsWithoutReparsePoints(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private IEnumerable<LibraryEntry> EnumerateExternalEntries(HashSet<string> availableRoots, CancellationToken cancellationToken)
    {
        foreach (var root in _externalRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsExternalRootAvailable(root))
            {
                RemoveExternalIndex(root);
                continue;
            }

            IReadOnlyList<LibraryEntry> entries;
            try
            {
                if (!_externalIndexes.TryGetValue(root, out var index))
                {
                    index = new LibraryDirectoryIndex(root);
                    _externalIndexes.Add(root, index);
                }
                entries = index.GetEntries((directory, size) => BuildLibraryEntry(directory, size, root), cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RemoveExternalIndex(root);
                _logger.LogDebug(ex, "外部书库目前无法读取：{Path}", root);
                continue;
            }

            availableRoots.Add(root);
            foreach (var entry in entries) yield return entry;
        }
    }

    private void RemoveExternalIndex(string root)
    {
        if (_externalIndexes.Remove(root, out var index)) index.Dispose();
    }

    internal string? FindExternalRoot(string path) =>
        Volatile.Read(ref _externalRoots).FirstOrDefault(root => IsDirectoryInside(path, root));

    internal string ResolveReadableLibraryRoot(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory)) throw new ArgumentException("漫画目录不存在");
        var candidate = Path.GetFullPath(rootDirectory);
        var external = FindExternalRoot(candidate);
        if (external is null) return ResolveLibraryRoot(candidate);

        if (!IsExternalRootAvailable(external) || !Directory.Exists(candidate) ||
            !SamePath(Path.GetDirectoryName(candidate), external) || !IsWithoutReparsePoints(candidate) ||
            EnumerateChapterDirectories(candidate, skipLinks: true).Count == 0)
            throw new UnauthorizedAccessException("漫画目前不在可读取的外部书库中。");
        return candidate;
    }

    private string ResolveExternalReaderImage(string imagePath, string externalRoot)
    {
        var chapter = Path.GetDirectoryName(imagePath);
        var manga = chapter is null ? null : Path.GetDirectoryName(chapter);
        if (chapter is null || !IsExternalRootAvailable(externalRoot) || !IsWithoutReparsePoints(imagePath) ||
            !(SamePath(manga, externalRoot) && EnumerateChapterDirectories(chapter, skipLinks: true).Count > 0 ||
              manga is not null && IsPotentialChapterDirectoryName(Path.GetFileName(chapter)) &&
              SamePath(Path.GetDirectoryName(manga), externalRoot)))
            throw new UnauthorizedAccessException("图片不在可读取的外部书库中。");

        return imagePath;
    }

    internal LibraryMetadata? LoadReadableLibraryMetadata(string directory, bool skipLinks)
    {
        if (skipLinks)
        {
            var metadata = Path.Combine(directory, "元数据.json");
            try { if (IsLink(metadata) || IsLink(metadata + ".bak")) return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        return LoadLibraryMetadata(directory);
    }

    private static bool IsLink(string file)
    {
        try { return (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }
}
