using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Comic.WinUI.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualBasic.FileIO;

namespace Comic.WinUI.Services.Native;

/// <summary>
/// 书库存储服务:管理存储根目录、漫画元数据读写,以及章节目录的枚举与路径校验。
/// 下载调度、CBZ 导出与阅读器都依赖本服务提供的统一目录约定。
/// </summary>
public sealed partial class LibraryStorageService : IDisposable
{
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp"];
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = SnakeCaseNamingPolicy.Instance,
        WriteIndented = true,
    };

    private readonly ILogger<LibraryStorageService> _logger;
    private readonly Action<string> _recycleDirectory;
    private readonly Action<string, string, bool> _copyFile;
    private readonly object _libraryCacheLock = new();
    private LibraryDirectoryIndex _index;
    internal int IndexedEntryBuildCount => _index.RebuiltEntryCount;

    public LibraryStorageService(ApplicationSettingsService applicationSettings, ILogger<LibraryStorageService>? logger = null)
        : this(applicationSettings.StorageRoot, logger)
    {
        _storagePreferences = applicationSettings;
        _externalRoots = ReadExternalRoots(applicationSettings.ExternalLibraryRoots);
        ConfigureLibrarySnapshot(applicationSettings.SettingsDirectory);
    }

    internal LibraryStorageService(
        string storageRoot,
        ILogger<LibraryStorageService>? logger = null,
        Action<string>? recycleDirectory = null,
        Action<string, string, bool>? copyFile = null)
    {
        _logger = logger ?? NullLogger<LibraryStorageService>.Instance;
        _recycleDirectory = recycleDirectory ?? MoveDirectoryToRecycleBin;
        _copyFile = copyFile ?? File.Copy;
        var requestedStorageRoot = Path.GetFullPath(storageRoot);
        Directory.CreateDirectory(requestedStorageRoot);
        StorageRoot = ResolveExistingDirectoryPath(requestedStorageRoot);
        _index = new LibraryDirectoryIndex(StorageRoot);
    }

    public string StorageRoot { get; private set; }
    internal event EventHandler? DownloadLibraryChanged;

    public Task<SettingsResponse> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new SettingsResponse
        {
            StorageRoot = StorageRoot,
            LegacyRoot = string.Empty,
            DownloadRunnerConfigured = true,
            SupportedSites = [SiteCatalog.Key],
        });
    }

    /// <summary>切换存储根目录:创建并解析目标目录,更新 <see cref="StorageRoot"/>。</summary>
    public string SwitchStorageRoot(string requestedRoot)
    {
        var requested = Path.GetFullPath(Environment.ExpandEnvironmentVariables(requestedRoot.Trim()));
        lock (_libraryCacheLock)
        {
            var resolved = Directory.Exists(requested) ? ResolveExistingDirectoryPath(requested) : requested;
            if (_externalRoots.Any(root => PathsOverlap(resolved, root)))
                throw new InvalidOperationException("下载目录与外部书库重叠。请先解除对应挂载。");
            if (SamePath(resolved, StorageRoot)) return StorageRoot;
            Directory.CreateDirectory(resolved);
            var index = new LibraryDirectoryIndex(resolved);
            _index.Dispose();
            StorageRoot = resolved;
            _index = index;
        }
        return StorageRoot;
    }

    public void InvalidateLibraryCache(string? rootDirectory = null)
    {
        lock (_libraryCacheLock)
        {
            _index.Invalidate(rootDirectory);
            foreach (var index in _externalIndexes.Values) index.Invalidate(rootDirectory);
        }
    }

    public void Dispose()
    {
        lock (_libraryCacheLock)
        {
            _index.Dispose();
            foreach (var index in _externalIndexes.Values) index.Dispose();
            _externalIndexes.Clear();
        }
    }

    // ---- 元数据 ----

    public LibraryMetadata? LoadLibraryMetadata(string rootDirectory)
    {
        try
        {
            var path = Path.Combine(rootDirectory, "元数据.json");
            var metadata = AtomicJsonFile.Read<LibraryMetadata>(path, out var json, JsonOptions);
            if (metadata is null || json is null) return null;
            // 兼容字段直接使用已接受的 JSON；不重复读盘，也不混入无效主文件的字段。
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return metadata;

            if (string.IsNullOrWhiteSpace(metadata.MangaTitle))
            {
                metadata.MangaTitle = ReadMetadataString(document.RootElement, "name", "title", "comic_name", "book_name");
            }

            if (metadata.Authors.Count == 0)
            {
                metadata.Authors = ReadMetadataStrings(document.RootElement, "author", "authors", "writer", "writers", "artist", "artists");
            }

            return metadata;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取漫画元数据失败: {Path}", Path.Combine(rootDirectory, "元数据.json"));
            return null;
        }
    }

    public void SaveLibraryMetadata(
        JmMangaInfo manga,
        string mangaUrl,
        string rootDirectory,
        bool completed,
        IReadOnlyCollection<FailedChapterRecord> failures)
    {
        if (manga is null || string.IsNullOrWhiteSpace(rootDirectory)) return;
        var downloaded = EnumerateChapterContents(rootDirectory).Select(chapter =>
        {
            var order = ChapterOrder(chapter.Directory.Name);
            var remoteChapter = manga.Chapters.FirstOrDefault(item => item.Order == order);
            return new DownloadedChapterRecord
            {
                Order = order,
                DirName = chapter.Directory.Name,
                Title = remoteChapter?.Title is { Length: > 0 } title ? title : ChapterTitle(chapter.Directory.Name),
                ImageCount = chapter.Images.Count,
            };
        }).OrderBy(record => record.Order).ToList();
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var existing = LoadLibraryMetadata(rootDirectory);
        var metadata = new LibraryMetadata
        {
            SchemaVersion = 1,
            SiteKey = SiteCatalog.Key,
            SiteName = SiteCatalog.DisplayName,
            MangaTitle = manga.Title,
            Authors = manga.Authors
                .Where(author => !string.IsNullOrWhiteSpace(author))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            MangaUrl = mangaUrl,
            RootDirectory = rootDirectory,
            CoverUrl = manga.CoverUrl,
            TotalChapters = manga.Chapters.Count,
            DownloadedChapterCount = downloaded.Count,
            LastDownloadedChapterTitle = downloaded.LastOrDefault()?.Title ?? string.Empty,
            LastDownloadedChapterOrder = downloaded.LastOrDefault()?.Order,
            DownloadedChapters = downloaded,
            Completed = completed && failures.Count == 0 && downloaded.Count >= manga.Chapters.Count,
            IsFavorite = existing?.IsFavorite ?? false,
            CreatedAt = existing?.CreatedAt is { Length: > 0 } created ? created : now,
            SavedAt = now,
            LastFailedChapterRecords = failures.ToList(),
            LastFailedChapterCount = failures.Count,
        };
        WriteJsonAtomically(Path.Combine(rootDirectory, "元数据.json"), metadata);
        InvalidateLibraryCache(rootDirectory);
        DownloadLibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<LibraryEntry> EnumerateLibraryEntries(CancellationToken cancellationToken = default,
        bool includeUnavailable = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_libraryCacheLock)
        {
            var managed = MergeEntries(_index.GetEntries((directory, size) => BuildLibraryEntry(directory, size), cancellationToken));
            var availableRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var live = managed.Concat(EnumerateExternalEntries(availableRoots, cancellationToken)).ToArray();
            cancellationToken.ThrowIfCancellationRequested();
            var previous = ReadLibrarySnapshot();
            var cached = previous is not null && SamePath(previous.StorageRoot, StorageRoot) ? previous.Entries : [];
            var offlineRoots = _externalRoots.Where(root => !availableRoots.Contains(root) && !PathsOverlap(root, StorageRoot))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var snapshot = live.Concat(cached.Where(entry => offlineRoots.Contains(entry.ExternalRoot) &&
                    SamePath(Path.GetDirectoryName(entry.RootDirectory), entry.ExternalRoot))
                .Select(entry => entry with { IsAvailable = false })).OrderBy(entry => entry.RootDirectory, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            SaveLibrarySnapshot(snapshot, previous);
            return Array.AsReadOnly(includeUnavailable ? snapshot : live);
        }
    }

    private LibraryEntry? BuildLibraryEntry(DirectoryInfo directory, long diskUsageBytes, string externalRoot = "")
    {
        var mounted = externalRoot.Length > 0;
        var chapters = EnumerateChapterDirectories(directory.FullName, skipLinks: mounted);
        if (chapters.Count == 0) return null;
        var metadata = LoadReadableLibraryMetadata(directory.FullName, skipLinks: mounted);
        var directoryMangaId = JmComicService.ParseMangaId(directory.Name).MangaId;
        var inferredMangaId = ResolveMangaId(metadata, directory.Name);
        var ordered = OrderChapterDirectories(chapters).ToList();
        var fallbackCover = EnumerateImages(directory.FullName, skipLinks: mounted).FirstOrDefault()
            ?? EnumerateImages(ordered[0].FullName, skipLinks: mounted).FirstOrDefault()
            ?? string.Empty;
        return new LibraryEntry(
            metadata?.MangaTitle is { Length: > 0 } metadataTitle &&
                !(directoryMangaId is not null && string.Equals(metadataTitle, directory.Name, StringComparison.Ordinal))
                ? metadataTitle
                : directoryMangaId is { Length: > 0 } mangaId ? $"JM{mangaId}" : directory.Name,
            metadata is null ? string.Empty : string.Join("、", metadata.Authors
                .Where(author => !string.IsNullOrWhiteSpace(author))
                .Distinct(StringComparer.OrdinalIgnoreCase)),
            metadata?.SiteName is { Length: > 0 } siteName
                ? siteName
                : inferredMangaId is null ? "本地漫画" : SiteCatalog.DisplayName,
            directory.FullName,
            !mounted && metadata?.MangaUrl is { Length: > 0 } mangaUrl
                ? mangaUrl
                : inferredMangaId is { Length: > 0 } id ? $"https://18comic.vip/album/{id}" : string.Empty,
            !mounted && metadata?.CoverUrl is { Length: > 0 } coverUrl ? coverUrl : fallbackCover,
            ordered.Count,
            metadata?.LastDownloadedChapterTitle is { Length: > 0 } lastTitle ? lastTitle : ChapterTitle(ordered[^1].Name),
            ParseDate(metadata?.SavedAt) ?? directory.LastWriteTime,
            metadata?.IsFavorite ?? false,
            metadata?.Completed ?? false,
            0)
        {
            MangaId = inferredMangaId ?? string.Empty,
            DiskUsageBytes = diskUsageBytes,
            AddedAt = directory.CreationTime,
            ExternalRoot = externalRoot,
            LocalCoverPath = fallbackCover,
            CoverRevision = fallbackCover.Length > 0 ? File.GetLastWriteTimeUtc(fallbackCover).Ticks : 0,
        };
    }

    private static IReadOnlyList<LibraryEntry> MergeEntries(IReadOnlyList<LibraryEntry> entries)
    {
        var deduplicated = entries
            .GroupBy(LibraryIdentityKey, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var best = group
                    .OrderByDescending(entry => entry.Completed)
                    .ThenByDescending(entry => entry.DownloadedChapterCount)
                    .ThenByDescending(entry => entry.SavedAt)
                    .First();
                return best with
                {
                    IsFavorite = group.Any(entry => entry.IsFavorite),
                    DuplicateDirectoryCount = group.Count() - 1,
                };
            })
            .ToList();
        return deduplicated.AsReadOnly();
    }

    private static string LibraryIdentityKey(LibraryEntry entry)
    {
        var mangaId = JmComicService.ParseMangaId(entry.MangaUrl).MangaId;
        return mangaId is null
            ? $"path:{entry.RootDirectory}"
            : $"{SiteCatalog.Key}:{mangaId}";
    }

    private static long CalculateDirectorySize(DirectoryInfo directory)
    {
        try { return directory.EnumerateFiles("*", System.IO.SearchOption.AllDirectories).Sum(file => file.Length); }
        catch (UnauthorizedAccessException) { return 0; }
        catch (IOException) { return 0; }
    }

    private static string? ResolveMangaId(LibraryMetadata? metadata, string directoryName) =>
        JmComicService.ParseMangaId(metadata?.MangaUrl ?? string.Empty).MangaId
        ?? JmComicService.ParseMangaId(directoryName).MangaId;

    /// <summary>切换漫画的收藏状态,返回切换后的状态。</summary>
    public bool ToggleFavorite(string rootDirectory)
    {
        var resolvedRoot = ResolveLibraryRoot(rootDirectory);
        var directoryName = Path.GetFileName(resolvedRoot);
        var inferredMangaId = JmComicService.ParseMangaId(directoryName).MangaId;
        var metadata = LoadLibraryMetadata(resolvedRoot) ?? new LibraryMetadata
        {
            SiteKey = SiteCatalog.Key,
            SiteName = inferredMangaId is null ? "本地漫画" : SiteCatalog.DisplayName,
            MangaTitle = inferredMangaId is null ? directoryName : $"JM{inferredMangaId}",
            RootDirectory = resolvedRoot,
            MangaUrl = inferredMangaId is null ? string.Empty : $"https://18comic.vip/album/{inferredMangaId}",
        };
        if (inferredMangaId is not null)
        {
            if (string.IsNullOrWhiteSpace(metadata.SiteKey)) metadata.SiteKey = SiteCatalog.Key;
            if (string.IsNullOrWhiteSpace(metadata.SiteName)) metadata.SiteName = SiteCatalog.DisplayName;
            if (string.IsNullOrWhiteSpace(metadata.MangaUrl)) metadata.MangaUrl = $"https://18comic.vip/album/{inferredMangaId}";
            if (string.IsNullOrWhiteSpace(metadata.MangaTitle) ||
                string.Equals(metadata.MangaTitle, directoryName, StringComparison.Ordinal))
            {
                metadata.MangaTitle = $"JM{inferredMangaId}";
            }
        }
        metadata.IsFavorite = !metadata.IsFavorite;
        metadata.SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        WriteJsonAtomically(Path.Combine(resolvedRoot, "元数据.json"), metadata);
        InvalidateLibraryCache(resolvedRoot);
        return metadata.IsFavorite;
    }

    /// <summary>
    /// 将漫画目录移入 Windows 回收站。同一站点漫画 ID 对应的重复目录会一并处理，
    /// 避免删除当前展示目录后，被去重隐藏的旧目录重新出现在书库中。
    /// </summary>
    public int DeleteManga(string rootDirectory)
    {
        var resolvedRoot = ResolveLibraryRoot(rootDirectory);
        var selectedMetadata = LoadLibraryMetadata(resolvedRoot);
        var mangaId = ResolveMangaId(selectedMetadata, Path.GetFileName(resolvedRoot));
        var targets = new List<string> { resolvedRoot };

        if (mangaId is not null)
        {
            foreach (var directory in new DirectoryInfo(StorageRoot).EnumerateDirectories())
            {
                if (SamePath(directory.FullName, resolvedRoot) ||
                    directory.Name.StartsWith('.') ||
                    directory.Name.EndsWith("_CBZ", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var metadata = LoadLibraryMetadata(directory.FullName);
                var candidateId = ResolveMangaId(metadata, directory.Name);
                if (candidateId != mangaId || EnumerateChapterDirectories(directory.FullName).Count == 0) continue;

                // 每个待删除目录都必须独立通过受管路径校验，不能仅凭元数据中的 ID 删除。
                targets.Add(ResolveLibraryRoot(directory.FullName));
            }
        }

        var uniqueTargets = targets
            .Distinct(StringComparer.OrdinalIgnoreCase)
            // 先处理重复目录，最后处理用户当前看到的主目录。
            .OrderBy(path => SamePath(path, resolvedRoot))
            .ToList();
        var deletedCount = 0;
        try
        {
            foreach (var target in uniqueTargets)
            {
                _recycleDirectory(target);
                deletedCount++;
            }
        }
        finally
        {
            InvalidateLibraryCache();
        }

        return deletedCount;
    }

    public DuplicateCleanupPreview PreviewDuplicateCleanup(string rootDirectory)
    {
        var primary = ResolveLibraryRoot(rootDirectory);
        Dictionary<string, (long Length, string Hash)>? primaryFiles = null;
        string? primaryError = null;
        try { primaryFiles = ReadCleanupInventory(primary); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            primaryError = "主目录无法完整校验，暂不清理。";
        }
        return new DuplicateCleanupPreview
        {
            PrimaryRoot = primary,
            Items = FindDuplicateDirectories(primary)
                .Select(path => InspectDuplicate(primary, path, primaryFiles, primaryError))
                .ToList(),
        };
    }

    private DuplicateCleanupItem InspectDuplicate(string primary, string path,
        Dictionary<string, (long Length, string Hash)>? primaryFiles, string? primaryError)
    {
        var reason = primaryError;
        try
        {
            if (reason is null)
            {
                var files = ReadCleanupInventory(path);
                if (files.Count == 0 || files.Any(file =>
                    !primaryFiles!.TryGetValue(file.Key, out var retained) || retained != file.Value))
                {
                    reason = "包含主目录没有的章节、不同内容或额外文件，已保留。";
                }
                else if (LoadLibraryMetadata(path)?.IsFavorite == true && LoadLibraryMetadata(primary)?.IsFavorite != true)
                {
                    reason = "此目录保存了收藏标记，请先将主目录设为收藏。";
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            reason = "文件正在变化、无法读取或包含链接，暂不清理。";
        }
        return new DuplicateCleanupItem
        {
            Directory = path,
            ChapterCount = EnumerateChapterDirectories(path).Count,
            SizeBytes = reason is null ? CalculateDirectorySize(new DirectoryInfo(path)) : 0,
            CanCleanup = reason is null,
            Reason = reason ?? "全部文件已在主目录中找到一致副本。",
        };
    }

    // 目录名可以变化，但章节序号和文件内容必须一致。未知附加文件也必须有副本。
    // 手动遍历并拒绝链接，防止递归进入书库外路径；读取失败时绝不当作空目录。
    private static Dictionary<string, (long Length, string Hash)> ReadCleanupInventory(string root)
    {
        var files = new Dictionary<string, (long Length, string Hash)>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.TryPop(out var directory))
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("不能清理包含目录链接的副本。");
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    entry.Name.StartsWith(".下载中_", StringComparison.Ordinal) ||
                    entry.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                    entry.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("副本包含链接或未完成文件。");
                if (entry is DirectoryInfo child) { pending.Push(child); continue; }
                var relative = Path.GetRelativePath(root, entry.FullName);
                if (relative.Equals("元数据.json", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = relative.Split(Path.DirectorySeparatorChar);
                if (parts.Length > 1 && Regex.IsMatch(parts[0], @"^\d+(?:_|$)"))
                    parts[0] = $"chapter:{ChapterOrder(parts[0])}";
                var key = string.Join('/', parts);
                using var input = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!files.TryAdd(key, (input.Length, Convert.ToHexString(SHA256.HashData(input)))))
                    throw new InvalidOperationException("章节序号重复，无法安全判断副本。");
            }
        }
        return files;
    }

    public int CleanupDuplicateDirectories(string rootDirectory, IReadOnlyCollection<string> confirmedDirectories)
    {
        var primary = ResolveLibraryRoot(rootDirectory);
        // 确认后重新读取并校验内容，不能只比较目录名。
        var current = PreviewDuplicateCleanup(primary).Items
            .Where(item => item.CanCleanup).Select(item => item.Directory).ToList();
        var confirmed = confirmedDirectories
            .Select(ResolveExistingDirectoryPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var expected = current.Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (!confirmed.SequenceEqual(expected, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("重复目录已发生变化，请重新预览后再清理。");

        var count = 0;
        try
        {
            foreach (var path in expected)
            {
                if (!InspectDuplicate(primary, path, ReadCleanupInventory(primary), null).CanCleanup)
                    throw new InvalidOperationException("副本内容已发生变化，请重新预览后再清理。");
                _recycleDirectory(path);
                count++;
            }
        }
        finally { InvalidateLibraryCache(); }
        return count;
    }

    private List<string> FindDuplicateDirectories(string primaryRoot)
    {
        var metadata = LoadLibraryMetadata(primaryRoot);
        var mangaId = ResolveMangaId(metadata, Path.GetFileName(primaryRoot));
        if (mangaId is null) return [];
        return new DirectoryInfo(StorageRoot).EnumerateDirectories()
            .Where(directory => !SamePath(directory.FullName, primaryRoot) &&
                (directory.Attributes & FileAttributes.ReparsePoint) == 0 &&
                !directory.Name.StartsWith('.') &&
                !directory.Name.EndsWith("_CBZ", StringComparison.OrdinalIgnoreCase) &&
                ResolveMangaId(LoadLibraryMetadata(directory.FullName), directory.Name) == mangaId &&
                EnumerateChapterDirectories(directory.FullName).Count > 0)
            .Select(directory => ResolveLibraryRoot(directory.FullName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ---- JM 目录导入 ----

    /// <summary>
    /// 扫描外部 JM 下载目录。扫描只读取直接子目录，不修改源目录或当前书库。
    /// 已存在但图片数量不同的同序号章节视为冲突，导入时不会覆盖。
    /// </summary>
    public JmLibraryImportPreview ScanJmImportDirectory(
        string sourceRoot,
        CancellationToken cancellationToken = default)
    {
        var scan = BuildJmImportScan(sourceRoot, cancellationToken);
        return new JmLibraryImportPreview
        {
            SourceRoot = scan.SourceRoot,
            DetectedMangaCount = scan.Plans.Count,
            NewMangaCount = scan.Plans.Count(plan => plan.TargetRoot is null),
            ExistingMangaCount = scan.Plans.Count(plan => plan.TargetRoot is not null),
            ImportableChapterCount = scan.Plans.Sum(plan => plan.Importable.Count),
            ExistingChapterCount = scan.Plans.Sum(plan => plan.ExistingCount),
            ConflictChapterCount = scan.Plans.Sum(plan => plan.ConflictCount),
            SkippedDirectoryCount = scan.SkippedDirectoryCount,
            ImportableImageCount = scan.Plans.Sum(plan => plan.Importable.Sum(chapter => chapter.Images.Count)),
            ImportableBytes = scan.Plans.Sum(plan => plan.Importable.Sum(chapter => chapter.TotalBytes)),
        };
    }

    /// <summary>
    /// 将外部 JM 目录中的缺失章节复制进当前书库。已有章节和冲突章节均不覆盖；
    /// 每部漫画先复制到临时目录，再以目录移动完成提交，失败时删除本轮新增内容。
    /// </summary>
    public JmLibraryImportResult ImportJmDirectory(
        string sourceRoot,
        CancellationToken cancellationToken = default)
    {
        var scan = BuildJmImportScan(sourceRoot, cancellationToken);
        var importedMangaCount = 0;
        var updatedMangaCount = 0;
        var importedChapterCount = 0;
        var failedMangaCount = 0;
        var failures = new List<string>();

        foreach (var plan in scan.Plans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (plan.Importable.Count == 0) continue;

            try
            {
                var targetRoot = plan.TargetRoot ?? Path.Combine(StorageRoot, plan.MangaId);
                if (!Directory.Exists(targetRoot))
                {
                    ImportNewManga(plan, targetRoot, cancellationToken);
                    importedMangaCount++;
                    importedChapterCount += plan.Importable.Count;
                }
                else
                {
                    importedChapterCount += ImportMissingChapters(plan, targetRoot, cancellationToken);
                    UpdateImportedMetadata(plan, targetRoot);
                    updatedMangaCount++;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failedMangaCount++;
                failures.Add($"JM{plan.MangaId}: {ex.Message}");
                _logger.LogWarning(ex, "导入 JM 漫画失败: {MangaId}", plan.MangaId);
            }
        }

        InvalidateLibraryCache();
        return new JmLibraryImportResult
        {
            ImportedMangaCount = importedMangaCount,
            UpdatedMangaCount = updatedMangaCount,
            ImportedChapterCount = importedChapterCount,
            ExistingChapterCount = scan.Plans.Sum(plan => plan.ExistingCount),
            ConflictChapterCount = scan.Plans.Sum(plan => plan.ConflictCount),
            SkippedDirectoryCount = scan.SkippedDirectoryCount,
            FailedMangaCount = failedMangaCount,
            Failures = failures,
        };
    }

    private JmImportScan BuildJmImportScan(string sourceRoot, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sourceRoot)) throw new ArgumentException("请选择 JM 下载目录。");
        if (!Directory.Exists(sourceRoot)) throw new DirectoryNotFoundException("选择的 JM 下载目录不存在。");

        var source = ResolveExistingDirectoryPath(sourceRoot);
        if (SamePath(source, StorageRoot) || IsDirectoryInside(source, StorageRoot))
            throw new InvalidOperationException("选择的目录已经位于当前书库中，无需重复导入。");
        if (IsDirectoryInside(StorageRoot, source))
            throw new InvalidOperationException("不能选择包含当前书库的上级目录，请选择具体的 JM 下载目录。");

        var sourceDirectories = new List<DirectoryInfo>();
        var selectedDirectory = new DirectoryInfo(source);
        if (TryResolveImportMangaId(selectedDirectory, out _) && EnumerateChapterDirectories(source).Count > 0)
        {
            sourceDirectories.Add(selectedDirectory);
        }
        else
        {
            sourceDirectories.AddRange(selectedDirectory.EnumerateDirectories()
                .Where(directory => !directory.Name.StartsWith(".", StringComparison.Ordinal)));
        }

        var candidates = new List<JmImportCandidate>();
        var skippedDirectoryCount = 0;
        foreach (var directory in sourceDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryResolveImportMangaId(directory, out var mangaId))
            {
                skippedDirectoryCount++;
                continue;
            }

            var chapters = EnumerateChapterContents(directory.FullName)
                .Select(content => CreateImportChapter(content, cancellationToken))
                .Where(chapter => chapter.Order > 0 && chapter.Images.Count > 0)
                .ToList();
            if (chapters.Count == 0)
            {
                skippedDirectoryCount++;
                continue;
            }

            candidates.Add(new JmImportCandidate(mangaId, directory, LoadLibraryMetadata(directory.FullName), chapters));
        }

        var plans = candidates
            .GroupBy(candidate => candidate.MangaId, StringComparer.Ordinal)
            .Select(group => BuildImportPlan(group.Key, group.ToList()))
            .OrderBy(plan => long.TryParse(plan.MangaId, out var id) ? id : long.MaxValue)
            .ToList();
        return new JmImportScan(source, plans, skippedDirectoryCount);
    }

    private JmImportPlan BuildImportPlan(string mangaId, IReadOnlyList<JmImportCandidate> candidates)
    {
        var representative = candidates
            .OrderByDescending(candidate => candidate.Metadata?.MangaTitle.Length ?? 0)
            .ThenByDescending(candidate => candidate.Chapters.Count)
            .First();
        var sourceChapters = candidates
            .SelectMany(candidate => candidate.Chapters)
            .GroupBy(chapter => chapter.Order)
            .Select(group => group.OrderByDescending(chapter => chapter.Images.Count).First())
            .OrderBy(chapter => chapter.Order)
            .ToList();
        var targetRoot = FindExistingMangaRoot(mangaId, representative.Metadata?.MangaTitle);
        var targetChapters = targetRoot is null
            ? new Dictionary<int, ChapterContent>()
            : EnumerateChapterContents(targetRoot)
                .Where(chapter => ChapterOrder(chapter.Directory.Name) > 0)
                .GroupBy(chapter => ChapterOrder(chapter.Directory.Name))
                .ToDictionary(group => group.Key, group => group.OrderByDescending(chapter => chapter.Images.Count).First());

        var importable = new List<JmImportChapter>();
        var existingCount = 0;
        var conflictCount = 0;
        foreach (var sourceChapter in sourceChapters)
        {
            if (!targetChapters.TryGetValue(sourceChapter.Order, out var targetChapter))
            {
                importable.Add(sourceChapter);
            }
            else if (targetChapter.Images.Count == sourceChapter.Images.Count)
            {
                existingCount++;
            }
            else
            {
                conflictCount++;
            }
        }

        return new JmImportPlan(
            mangaId,
            representative.Directory,
            representative.Metadata,
            targetRoot,
            importable,
            existingCount,
            conflictCount);
    }

    private string? FindExistingMangaRoot(string mangaId, string? title)
    {
        return new DirectoryInfo(StorageRoot).EnumerateDirectories()
            .Where(directory => !directory.Name.StartsWith(".", StringComparison.Ordinal))
            .Select(directory => new
            {
                Directory = directory,
                Metadata = LoadLibraryMetadata(directory.FullName),
                Chapters = EnumerateChapterDirectories(directory.FullName).Count,
            })
            .Where(candidate =>
            {
                var candidateId = ResolveMangaId(candidate.Metadata, candidate.Directory.Name);
                return string.Equals(candidateId, mangaId, StringComparison.Ordinal) ||
                    (candidateId is null && !string.IsNullOrWhiteSpace(title) &&
                        string.Equals(candidate.Metadata?.MangaTitle, title, StringComparison.OrdinalIgnoreCase));
            })
            .OrderByDescending(candidate => candidate.Metadata?.Completed ?? false)
            .ThenByDescending(candidate => candidate.Chapters)
            .ThenByDescending(candidate => candidate.Directory.LastWriteTime)
            .Select(candidate => candidate.Directory.FullName)
            .FirstOrDefault();
    }

    private void ImportNewManga(JmImportPlan plan, string targetRoot, CancellationToken cancellationToken)
    {
        if (Directory.Exists(targetRoot)) throw new IOException("目标目录已存在但无法识别，请手动处理后重试。");
        var stagingParent = Path.Combine(StorageRoot, ".comic_import");
        var stagingRoot = Path.Combine(stagingParent, $"{plan.MangaId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingRoot);
        try
        {
            foreach (var chapter in plan.Importable)
            {
                CopyChapter(chapter, Path.Combine(stagingRoot, chapter.Directory.Name), cancellationToken);
            }

            CopyRootImages(plan.SourceDirectory.FullName, stagingRoot, cancellationToken);
            UpdateImportedMetadata(plan, stagingRoot);
            Directory.Move(stagingRoot, targetRoot);
        }
        catch
        {
            if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, true);
            throw;
        }
        finally
        {
            TryDeleteEmptyDirectory(stagingParent);
        }
    }

    private int ImportMissingChapters(JmImportPlan plan, string targetRoot, CancellationToken cancellationToken)
    {
        var committed = new List<string>();
        try
        {
            foreach (var chapter in plan.Importable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = Path.Combine(targetRoot, chapter.Directory.Name);
                if (Directory.Exists(destination))
                    throw new IOException($"章节目录“{chapter.Directory.Name}”已存在，未执行覆盖。");

                var temporary = Path.Combine(targetRoot, $".importing_{Guid.NewGuid():N}");
                try
                {
                    CopyChapter(chapter, temporary, cancellationToken);
                    Directory.Move(temporary, destination);
                    committed.Add(destination);
                }
                catch
                {
                    if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
                    throw;
                }
            }

            return committed.Count;
        }
        catch
        {
            foreach (var directory in committed.Where(Directory.Exists)) Directory.Delete(directory, true);
            throw;
        }
    }

    private void CopyChapter(JmImportChapter chapter, string destination, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination);
        foreach (var image in chapter.Images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _copyFile(image, Path.Combine(destination, Path.GetFileName(image)), false);
        }
    }

    private void CopyRootImages(string sourceRoot, string targetRoot, CancellationToken cancellationToken)
    {
        foreach (var image in EnumerateImages(sourceRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = Path.Combine(targetRoot, Path.GetFileName(image));
            if (!File.Exists(destination)) _copyFile(image, destination, false);
        }
    }

    private void UpdateImportedMetadata(JmImportPlan plan, string targetRoot)
    {
        var existing = LoadLibraryMetadata(targetRoot);
        var source = plan.Metadata;
        var downloaded = EnumerateChapterContents(targetRoot)
            .Select(chapter => new DownloadedChapterRecord
            {
                Order = ChapterOrder(chapter.Directory.Name),
                DirName = chapter.Directory.Name,
                Title = ChapterTitle(chapter.Directory.Name, source ?? existing),
                ImageCount = chapter.Images.Count,
            })
            .Where(chapter => chapter.Order > 0)
            .OrderBy(chapter => chapter.Order)
            .ToList();
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var sourceTitle = source?.MangaTitle;
        var fallbackTitle = plan.SourceDirectory.Name == plan.MangaId ? $"JM{plan.MangaId}" : plan.SourceDirectory.Name;
        var metadata = new LibraryMetadata
        {
            SchemaVersion = Math.Max(existing?.SchemaVersion ?? 0, 1),
            SiteKey = SiteCatalog.Key,
            SiteName = SiteCatalog.DisplayName,
            MangaTitle = !string.IsNullOrWhiteSpace(existing?.MangaTitle) ? existing.MangaTitle :
                !string.IsNullOrWhiteSpace(sourceTitle) ? sourceTitle : fallbackTitle,
            Authors = existing?.Authors.Count > 0 ? existing.Authors : source?.Authors ?? [],
            MangaUrl = $"https://18comic.vip/album/{plan.MangaId}",
            RootDirectory = targetRoot,
            CoverUrl = !string.IsNullOrWhiteSpace(existing?.CoverUrl) ? existing.CoverUrl : source?.CoverUrl ?? string.Empty,
            TotalChapters = Math.Max(existing?.TotalChapters ?? 0, downloaded.Count),
            DownloadedChapterCount = downloaded.Count,
            LastDownloadedChapterTitle = downloaded.LastOrDefault()?.Title ?? string.Empty,
            LastDownloadedChapterOrder = downloaded.LastOrDefault()?.Order,
            DownloadedChapters = downloaded,
            Completed = existing?.Completed ?? false,
            IsFavorite = existing?.IsFavorite ?? source?.IsFavorite ?? false,
            CreatedAt = !string.IsNullOrWhiteSpace(existing?.CreatedAt) ? existing.CreatedAt :
                !string.IsNullOrWhiteSpace(source?.CreatedAt) ? source.CreatedAt : now,
            SavedAt = now,
            LastFailedChapterRecords = existing?.LastFailedChapterRecords ?? [],
            LastFailedChapterCount = existing?.LastFailedChapterCount ?? 0,
        };
        WriteJsonAtomically(Path.Combine(targetRoot, "元数据.json"), metadata);
    }

    private JmImportChapter CreateImportChapter(ChapterContent content, CancellationToken cancellationToken)
    {
        long totalBytes = 0;
        foreach (var image in content.Images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { totalBytes += new FileInfo(image).Length; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return new JmImportChapter(ChapterOrder(content.Directory.Name), content.Directory, content.Images, totalBytes);
    }

    private bool TryResolveImportMangaId(DirectoryInfo directory, out string mangaId)
    {
        var metadata = LoadLibraryMetadata(directory.FullName);
        mangaId = ResolveMangaId(metadata, directory.Name) ?? string.Empty;
        return mangaId.Length > 0;
    }

    private static bool IsDirectoryInside(string candidate, string parent)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(parent), Path.GetFullPath(candidate));
        return relative is not ("." or "..") && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative);
    }

    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
        catch
        {
            // 临时目录清理失败不影响已完成的导入。
        }
    }

    // ---- 目录与文件工具 ----

    public List<DirectoryInfo> EnumerateChapterDirectories(string rootDirectory, bool skipLinks = false)
    {
        try
        {
            return new DirectoryInfo(rootDirectory).EnumerateDirectories()
                .Where(directory => IsPotentialChapterDirectoryName(directory.Name) &&
                    (!skipLinks || !directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) &&
                    ContainsImageFile(directory.FullName, skipLinks))
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "枚举章节目录失败: {Path}", rootDirectory);
            return [];
        }
    }

    internal List<ChapterContent> EnumerateChapterContents(string rootDirectory, bool skipLinks = false)
    {
        try
        {
            var chapters = new List<ChapterContent>();
            foreach (var directory in new DirectoryInfo(rootDirectory).EnumerateDirectories())
            {
                if (!IsPotentialChapterDirectoryName(directory.Name) ||
                    (skipLinks && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))) continue;
                var images = EnumerateImages(directory.FullName, skipLinks);
                if (images.Count > 0) chapters.Add(new ChapterContent(directory, images));
            }
            return chapters;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "枚举章节内容失败: {Path}", rootDirectory);
            return [];
        }
    }

    public List<string> EnumerateImages(string chapterDirectory, bool skipLinks = false)
    {
        try
        {
            return Directory.EnumerateFiles(chapterDirectory)
                .Where(file => ImageExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) &&
                    (!skipLinks || !IsLink(file)))
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "枚举图片失败: {Path}", chapterDirectory);
            return [];
        }
    }

    public bool ContainsImageFile(string directory, bool skipLinks = false)
    {
        try
        {
            return Directory.EnumerateFiles(directory)
                .Any(file => ImageExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) &&
                    (!skipLinks || !IsLink(file)));
        }
        catch
        {
            return false;
        }
    }

    public static bool IsPotentialChapterDirectoryName(string name)
    {
        return !string.IsNullOrWhiteSpace(name) &&
            Path.GetFileName(name) == name &&
            !name.StartsWith(".", StringComparison.Ordinal) &&
            !name.EndsWith("_CBZ", StringComparison.OrdinalIgnoreCase);
    }

    public IOrderedEnumerable<DirectoryInfo> OrderChapterDirectories(IEnumerable<DirectoryInfo> directories) =>
        directories.OrderBy(directory => ChapterOrder(directory.Name))
            .ThenBy(directory => directory.Name, StringComparer.OrdinalIgnoreCase);

    public static int ChapterOrder(string directoryName)
    {
        var match = Regex.Match(directoryName, @"\d+");
        return match.Success && int.TryParse(match.Value, out var order) ? order : int.MaxValue;
    }

    public static string ChapterTitle(string directoryName)
    {
        var separator = directoryName.IndexOf('_');
        return separator > 0 &&
            separator < directoryName.Length - 1 &&
            directoryName[..separator].All(char.IsDigit)
                ? directoryName[(separator + 1)..]
                : directoryName;
    }

    public static string ChapterTitle(string directoryName, LibraryMetadata? metadata)
    {
        var order = ChapterOrder(directoryName);
        var record = metadata?.DownloadedChapters.FirstOrDefault(chapter =>
            string.Equals(chapter.DirName, directoryName, StringComparison.OrdinalIgnoreCase) ||
            (order != int.MaxValue && chapter.Order == order));
        return record?.Title is { Length: > 0 } title ? title : ChapterTitle(directoryName);
    }

    // ---- 受管路径校验 ----

    public string ResolveLibraryRoot(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory)) throw new ArgumentException("漫画目录不存在");
        if (FindExternalRoot(Path.GetFullPath(rootDirectory)) is not null)
            throw new UnauthorizedAccessException("外部书库以只读方式挂载。");
        if (!Directory.Exists(rootDirectory)) throw new DirectoryNotFoundException("漫画目录不存在");
        var candidate = ResolveExistingDirectoryPath(rootDirectory);
        if (!SamePath(Directory.GetParent(candidate)?.FullName, StorageRoot) || EnumerateChapterDirectories(candidate).Count == 0)
            throw new UnauthorizedAccessException("漫画目录不在受管理的书库中");
        return candidate;
    }

    public string ResolveChapterDirectory(string rootDirectory, string chapterDirectoryName)
    {
        var root = ResolveReadableLibraryRoot(rootDirectory);
        var mounted = FindExternalRoot(root) is not null;
        if (string.IsNullOrWhiteSpace(chapterDirectoryName) ||
            Path.GetFileName(chapterDirectoryName) != chapterDirectoryName ||
            !IsPotentialChapterDirectoryName(chapterDirectoryName))
            throw new ArgumentException("章节目录名称无效");
        var chapterPath = Path.GetFullPath(Path.Combine(root, chapterDirectoryName));
        if (!Directory.Exists(chapterPath))
            throw new DirectoryNotFoundException("章节目录不存在");
        if (mounted && !IsWithoutReparsePoints(chapterPath))
            throw new UnauthorizedAccessException("外部书库中的链接章节不可读取。");
        var chapter = ResolveExistingDirectoryPath(chapterPath);
        if (!SamePath(Directory.GetParent(chapter)?.FullName, root) || !ContainsImageFile(chapter, mounted))
            throw new UnauthorizedAccessException("章节目录不在当前漫画目录中");
        return chapter;
    }

    public string ResolveReaderImage(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) throw new ArgumentException("图片路径无效");
        if (!File.Exists(imagePath) || !ImageExtensions.Contains(Path.GetExtension(imagePath), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("图片路径无效");
        var fullPath = Path.GetFullPath(imagePath);
        if (FindExternalRoot(fullPath) is { } externalRoot)
            return ResolveExternalReaderImage(fullPath, externalRoot);
        var candidate = ResolveExistingFilePath(fullPath);
        var imageDirectory = Directory.GetParent(candidate)?.FullName;
        if (imageDirectory is null)
            throw new UnauthorizedAccessException("图片不在受管理的书库中");

        var imageDirectoryParent = Directory.GetParent(imageDirectory)?.FullName;
        var isMangaCover = SamePath(imageDirectoryParent, StorageRoot) &&
            EnumerateChapterDirectories(imageDirectory).Count > 0;
        if (isMangaCover) return candidate;

        var mangaDirectory = imageDirectoryParent;
        var isChapterImage = mangaDirectory is not null &&
            IsPotentialChapterDirectoryName(Path.GetFileName(imageDirectory)) &&
            SamePath(Directory.GetParent(mangaDirectory)?.FullName, StorageRoot) &&
            ContainsImageFile(imageDirectory);
        if (!isChapterImage)
            throw new UnauthorizedAccessException("图片不在受管理的书库中");
        return candidate;
    }

    // ---- 通用工具 ----

    public void WriteJsonAtomically<T>(string path, T value)
    {
        try
        {
            AtomicJsonFile.Write(path, value, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "原子写入失败: {Path}", path);
        }
    }

    public static DateTime? ParseDate(string? value) => DateTime.TryParse(value, out var result) ? result : null;

    public static bool SamePath(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) &&
        string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    public static string ResolveExistingDirectoryPath(string path)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(path));
        return Path.GetFullPath(directory.ResolveLinkTarget(true)?.FullName ?? directory.FullName);
    }

    public static string ResolveExistingFilePath(string path)
    {
        var file = new FileInfo(Path.GetFullPath(path));
        return Path.GetFullPath(file.ResolveLinkTarget(true)?.FullName ?? file.FullName);
    }

    private static void MoveDirectoryToRecycleBin(string directory)
    {
        FileSystem.DeleteDirectory(
            directory,
            UIOption.OnlyErrorDialogs,
            RecycleOption.SendToRecycleBin,
            UICancelOption.ThrowException);
    }

    private static string ReadMetadataString(JsonElement root, params string[] propertyNames)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!propertyNames.Contains(property.Name, StringComparer.OrdinalIgnoreCase) ||
                property.Value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var value = property.Value.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }

        return string.Empty;
    }

    private static List<string> ReadMetadataStrings(JsonElement root, params string[] propertyNames)
    {
        var values = new List<string>();
        foreach (var property in root.EnumerateObject())
        {
            if (!propertyNames.Contains(property.Name, StringComparer.OrdinalIgnoreCase)) continue;

            if (property.Value.ValueKind == JsonValueKind.String)
            {
                AddMetadataString(values, property.Value.GetString());
            }
            else if (property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in property.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String) AddMetadataString(values, item.GetString());
                }
            }
        }

        return values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void AddMetadataString(List<string> values, string? value)
    {
        var trimmed = value?.Trim();
        if (!string.IsNullOrWhiteSpace(trimmed)) values.Add(trimmed);
    }
}

public sealed record LibraryEntry(
    string Title,
    string Author,
    string SiteName,
    string RootDirectory,
    string MangaUrl,
    string CoverUrl,
    int DownloadedChapterCount,
    string LastDownloadedChapterTitle,
    DateTime SavedAt,
    bool IsFavorite,
    bool Completed,
    int DuplicateDirectoryCount)
{
    public string MangaId { get; init; } = string.Empty;
    public long DiskUsageBytes { get; init; }
    public DateTime AddedAt { get; init; }
    public string ExternalRoot { get; init; } = string.Empty;
    public bool IsAvailable { get; init; } = true;
    public string LocalCoverPath { get; init; } = string.Empty;
    public long CoverRevision { get; init; }
}

internal sealed record ChapterContent(DirectoryInfo Directory, IReadOnlyList<string> Images);

internal sealed record JmImportScan(string SourceRoot, IReadOnlyList<JmImportPlan> Plans, int SkippedDirectoryCount);

internal sealed record JmImportCandidate(
    string MangaId,
    DirectoryInfo Directory,
    LibraryMetadata? Metadata,
    IReadOnlyList<JmImportChapter> Chapters);

internal sealed record JmImportPlan(
    string MangaId,
    DirectoryInfo SourceDirectory,
    LibraryMetadata? Metadata,
    string? TargetRoot,
    IReadOnlyList<JmImportChapter> Importable,
    int ExistingCount,
    int ConflictCount);

internal sealed record JmImportChapter(
    int Order,
    DirectoryInfo Directory,
    IReadOnlyList<string> Images,
    long TotalBytes);

public sealed class LibraryMetadata
{
    [JsonPropertyName("schema_version")] public int SchemaVersion { get; set; }
    [JsonPropertyName("site_key")] public string SiteKey { get; set; } = string.Empty;
    [JsonPropertyName("site_name")] public string SiteName { get; set; } = string.Empty;
    [JsonPropertyName("manga_title")] public string MangaTitle { get; set; } = string.Empty;
    [JsonPropertyName("authors")] public List<string> Authors { get; set; } = [];
    [JsonPropertyName("manga_url")] public string MangaUrl { get; set; } = string.Empty;
    [JsonPropertyName("root_dir")] public string RootDirectory { get; set; } = string.Empty;
    [JsonPropertyName("cover_url")] public string CoverUrl { get; set; } = string.Empty;
    [JsonPropertyName("total_chapters")] public int TotalChapters { get; set; }
    [JsonPropertyName("downloaded_chapter_count")] public int DownloadedChapterCount { get; set; }
    [JsonPropertyName("last_downloaded_chapter_title")] public string LastDownloadedChapterTitle { get; set; } = string.Empty;
    [JsonPropertyName("last_downloaded_chapter_order")] public int? LastDownloadedChapterOrder { get; set; }
    [JsonPropertyName("downloaded_chapters")] public List<DownloadedChapterRecord> DownloadedChapters { get; set; } = [];
    [JsonPropertyName("completed")] public bool Completed { get; set; }
    [JsonPropertyName("is_favorite")] public bool IsFavorite { get; set; }
    [JsonPropertyName("saved_at")] public string SavedAt { get; set; } = string.Empty;
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = string.Empty;
    [JsonPropertyName("last_failed_chapter_records")] public List<FailedChapterRecord> LastFailedChapterRecords { get; set; } = [];
    [JsonPropertyName("last_failed_chapter_count")] public int LastFailedChapterCount { get; set; }
}

public sealed class DownloadedChapterRecord
{
    [JsonPropertyName("order")] public int Order { get; set; }
    [JsonPropertyName("dir_name")] public string DirName { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("image_count")] public int ImageCount { get; set; }
}

public sealed class FailedChapterRecord
{
    [JsonPropertyName("order")] public int Order { get; set; }
    [JsonPropertyName("slug")] public string Slug { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("reason")] public string Reason { get; set; } = string.Empty;
}
