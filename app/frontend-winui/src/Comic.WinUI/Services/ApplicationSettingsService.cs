using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Comic.WinUI.Services;

public sealed class ApplicationSettingsService
{
    public const string SystemTheme = "system";
    public const string LightTheme = "light";
    public const string DarkTheme = "dark";
    public const string SelectNone = "none";
    public const string SelectAll = "all";
    public const string SelectLatest = "latest";
    public const string ReaderPaged = "paged";
    public const string ReaderStrip = "strip";
    public const string DirectoryLayoutOrganized = "organized";
    public const string DirectoryLayoutJmCompatible = "jm-compatible";
    public const int StripZoomMinimum = 30;
    public const int StripZoomMaximum = 200;
    public const int DefaultStripZoom = 40;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly string _filePath;
    private readonly string? _defaultStorageRoot;
    private UserPreferences _preferences;
    private readonly bool _wasAlreadyConfigured;

    public ApplicationSettingsService()
        : this(ResolveSettingsDirectory())
    {
    }

    internal ApplicationSettingsService(string directory, string? defaultStorageRoot = null)
    {
        Directory.CreateDirectory(directory);
        _filePath = Path.Combine(directory, "app-settings.json");
        _defaultStorageRoot = defaultStorageRoot;
        _preferences = Load();
        _wasAlreadyConfigured = HasExistingAppData(directory);
    }

    public event EventHandler? ThemeChanged;
    public event EventHandler? DownloadPlanChanged;
    public event EventHandler? DownloadNotificationChanged;
    internal event EventHandler? AutomaticBackupChanged;

    public string StorageRoot =>
        string.IsNullOrWhiteSpace(_preferences.StorageRoot)
            ? _defaultStorageRoot ?? ResolveDefaultStorageRoot()
            : Environment.ExpandEnvironmentVariables(_preferences.StorageRoot);

    public string Theme => NormalizeTheme(_preferences.Theme);

    public string ChapterSelectionMode => NormalizeChapterSelection(_preferences.ChapterSelectionMode);

    public bool ExpandNavigationPane => _preferences.ExpandNavigationPane;

    public string DefaultReaderMode => NormalizeReaderMode(_preferences.DefaultReaderMode);

    public int DefaultStripZoomPercent => NormalizeStripZoom(_preferences.DefaultStripZoomPercent);

    public bool LibraryCompactList => _preferences.LibraryCompactList;
    internal IReadOnlyList<string> ExternalLibraryRoots => _preferences.ExternalLibraryRoots ?? [];
    public int LibraryPageSize => NormalizeLibraryPageSize(_preferences.LibraryPageSize);

    public int DownloadConcurrency => NormalizeConcurrency(_preferences.DownloadConcurrency);

    public int ChapterRetryCount => NormalizeRetryCount(_preferences.ChapterRetryCount);

    public string DownloadDirectoryLayout => NormalizeDirectoryLayout(_preferences.DownloadDirectoryLayout);
    public bool CheckUpdatesOnStartup => _preferences.CheckUpdatesOnStartup;
    public int MaxConcurrentDownloadTasks => Math.Clamp(_preferences.MaxConcurrentDownloadTasks, 1, 8);
    public int DownloadSpeedLimitKbps => Math.Clamp(_preferences.DownloadSpeedLimitKbps, 0, 102400);
    public bool DownloadScheduleEnabled => _preferences.DownloadScheduleEnabled;
    public bool ResumeDownloadsOnStartup => _preferences.ResumeDownloadsOnStartup;
    public bool MinimizeToTray => _preferences.MinimizeToTray;
    public bool NotifyDownloadBatches => _preferences.NotifyDownloadBatches;
    internal bool ShouldShowQuickSetup => !_wasAlreadyConfigured && !_preferences.FirstRunSetupCompleted;
    internal bool AutomaticBackupsEnabled => Volatile.Read(ref _preferences).AutomaticBackupsEnabled;
    internal string BatchImportHotKey => _preferences.BatchImportHotKey ?? string.Empty;
    public TimeSpan DownloadScheduleTime => TimeSpan.TryParse(_preferences.DownloadScheduleTime, out var value) ? value : TimeSpan.Zero;

    public string SettingsDirectory => Path.GetDirectoryName(_filePath) ?? string.Empty;

    public static string ResolveSettingsDirectory() =>
        Environment.GetEnvironmentVariable("COMIC_DATA_DIR") is { Length: > 0 } configured
            ? Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured))
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Comic.WinUI");

    public void UpdatePreferences(string theme, string chapterSelectionMode)
    {
        UpdatePreferences(
            theme,
            chapterSelectionMode,
            ExpandNavigationPane,
            DefaultReaderMode,
            DefaultStripZoomPercent,
            LibraryPageSize,
            DownloadConcurrency,
            ChapterRetryCount);
    }

    public void UpdatePreferences(
        string theme,
        string chapterSelectionMode,
        bool expandNavigationPane,
        string defaultReaderMode,
        int defaultStripZoomPercent,
        int libraryPageSize)
    {
        UpdatePreferences(
            theme,
            chapterSelectionMode,
            expandNavigationPane,
            defaultReaderMode,
            defaultStripZoomPercent,
            libraryPageSize,
            DownloadConcurrency,
            ChapterRetryCount);
    }

    public void UpdatePreferences(
        string theme,
        string chapterSelectionMode,
        bool expandNavigationPane,
        string defaultReaderMode,
        int defaultStripZoomPercent,
        int libraryPageSize,
        int downloadConcurrency,
        int chapterRetryCount)
    {
        UpdatePreferences(
            theme,
            chapterSelectionMode,
            expandNavigationPane,
            defaultReaderMode,
            defaultStripZoomPercent,
            libraryPageSize,
            downloadConcurrency,
            chapterRetryCount,
            DownloadDirectoryLayout);
    }

    public void UpdatePreferences(
        string theme,
        string chapterSelectionMode,
        bool expandNavigationPane,
        string defaultReaderMode,
        int defaultStripZoomPercent,
        int libraryPageSize,
        int downloadConcurrency,
        int chapterRetryCount,
        string downloadDirectoryLayout)
    {
        var normalizedTheme = NormalizeTheme(theme);
        var themeChanged = !string.Equals(Theme, normalizedTheme, StringComparison.Ordinal);
        _preferences.Theme = normalizedTheme;
        _preferences.ChapterSelectionMode = NormalizeChapterSelection(chapterSelectionMode);
        _preferences.ExpandNavigationPane = expandNavigationPane;
        _preferences.DefaultReaderMode = NormalizeReaderMode(defaultReaderMode);
        _preferences.DefaultStripZoomPercent = NormalizeStripZoom(defaultStripZoomPercent);
        _preferences.LibraryPageSize = NormalizeLibraryPageSize(libraryPageSize);
        _preferences.DownloadConcurrency = NormalizeConcurrency(downloadConcurrency);
        _preferences.ChapterRetryCount = NormalizeRetryCount(chapterRetryCount);
        _preferences.DownloadDirectoryLayout = NormalizeDirectoryLayout(downloadDirectoryLayout);
        Save();
        if (themeChanged) ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateStorageRoot(string storageRoot)
    {
        _preferences.StorageRoot = Path.GetFullPath(storageRoot);
        Save();
    }

    public void UpdateCheckUpdatesOnStartup(bool enabled)
    {
        _preferences.CheckUpdatesOnStartup = enabled;
        Save();
    }

    public void UpdateMinimizeToTray(bool enabled)
    {
        var previous = _preferences.MinimizeToTray;
        if (previous == enabled) return;
        _preferences.MinimizeToTray = enabled;
        try { Save(); }
        catch { _preferences.MinimizeToTray = previous; throw; }
    }

    internal void UpdateBatchImportHotKey(string value)
    {
        var previous = _preferences.BatchImportHotKey;
        if (previous == value) return;
        _preferences.BatchImportHotKey = value;
        try { Save(); }
        catch { _preferences.BatchImportHotKey = previous; throw; }
    }

    public void UpdateNotifyDownloadBatches(bool enabled)
    {
        var previous = _preferences.NotifyDownloadBatches;
        if (previous == enabled) return;
        _preferences.NotifyDownloadBatches = enabled;
        try { Save(); }
        catch { _preferences.NotifyDownloadBatches = previous; throw; }
        DownloadNotificationChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void CompleteQuickSetup() =>
        SavePreferences(_preferences with { FirstRunSetupCompleted = true });

    internal void SaveQuickSetup(string storageRoot, int maxTasks, bool notifyDownloads) =>
        SavePreferences(_preferences with
        {
            StorageRoot = Path.GetFullPath(storageRoot),
            MaxConcurrentDownloadTasks = Math.Clamp(maxTasks, 1, 8),
            NotifyDownloadBatches = notifyDownloads,
            FirstRunSetupCompleted = true,
        });

    internal void NotifyQuickSetupChanges(int previousMaxTasks, bool previousNotification)
    {
        if (previousMaxTasks != MaxConcurrentDownloadTasks)
            DownloadPlanChanged?.Invoke(this, EventArgs.Empty);
        if (previousNotification != NotifyDownloadBatches)
            DownloadNotificationChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void UpdateAutomaticBackups(bool enabled)
    {
        if (AutomaticBackupsEnabled == enabled) return;
        SavePreferences(_preferences with { AutomaticBackupsEnabled = enabled });
        AutomaticBackupChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void UpdateExternalLibraryRoots(string[] roots)
    {
        var previous = _preferences.ExternalLibraryRoots;
        _preferences.ExternalLibraryRoots = roots;
        try { Save(); }
        catch { _preferences.ExternalLibraryRoots = previous; throw; }
    }

    public void UpdateLibraryCompactList(bool enabled)
    {
        var previous = _preferences.LibraryCompactList;
        _preferences.LibraryCompactList = enabled;
        try { Save(); }
        catch { _preferences.LibraryCompactList = previous; throw; }
    }

    public void UpdateResumeDownloadsOnStartup(bool enabled)
    {
        _preferences.ResumeDownloadsOnStartup = enabled;
        Save();
    }

    public void UpdateDownloadPlan(int maxConcurrentTasks, int speedLimitKbps, bool scheduleEnabled, TimeSpan scheduleTime)
    {
        _preferences.MaxConcurrentDownloadTasks = Math.Clamp(maxConcurrentTasks, 1, 8);
        _preferences.DownloadSpeedLimitKbps = Math.Clamp(speedLimitKbps, 0, 102400);
        _preferences.DownloadScheduleEnabled = scheduleEnabled;
        _preferences.DownloadScheduleTime = scheduleTime.ToString(@"hh\:mm");
        Save();
        DownloadPlanChanged?.Invoke(this, EventArgs.Empty);
    }

    public static string ResolveDefaultStorageRoot()
    {
        var configured = Environment.GetEnvironmentVariable("COMIC_DOWNLOAD_DIR")?.Trim();
        if (!string.IsNullOrWhiteSpace(configured))
            return Environment.ExpandEnvironmentVariables(configured);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(home, "Downloads");
        return Path.Combine(Directory.Exists(downloads) ? downloads : home, "ComicDownloads");
    }

    private bool HasExistingAppData(string directory)
    {
        string[] files = ["app-settings.json", "reading-progress.json", "reader-preferences.json",
            "search-history.json", "library-organization.json", "reading-bookmarks.json", "recent-archives.json", "library-follows.json"];
        foreach (var file in files)
        {
            var path = Path.Combine(directory, file);
            if (File.Exists(path) || File.Exists(path + ".bak")) return true;
        }
        return Directory.Exists(Path.Combine(StorageRoot, ".comic_state"));
    }

    private void SavePreferences(UserPreferences preferences)
    {
        AtomicJsonFile.Write(_filePath, preferences, JsonOptions);
        Volatile.Write(ref _preferences, preferences);
    }

    private UserPreferences Load()
    {
        try
        {
            return AtomicJsonFile.Read<UserPreferences>(_filePath, JsonOptions) ?? new UserPreferences();
        }
        catch
        {
            return new UserPreferences();
        }
    }

    private void Save()
    {
        AtomicJsonFile.Write(_filePath, _preferences, JsonOptions);
    }

    private static string NormalizeTheme(string? value) => value switch
    {
        LightTheme => LightTheme,
        DarkTheme => DarkTheme,
        _ => SystemTheme,
    };

    private static string NormalizeChapterSelection(string? value) => value switch
    {
        SelectAll => SelectAll,
        SelectLatest => SelectLatest,
        _ => SelectNone,
    };

    private static string NormalizeReaderMode(string? value) => value switch
    {
        ReaderStrip => ReaderStrip,
        _ => ReaderPaged,
    };

    internal static int NormalizeStripZoom(int value) =>
        Math.Clamp(value, StripZoomMinimum, StripZoomMaximum);

    private static int NormalizeLibraryPageSize(int value) => value switch
    {
        10 => 10,
        30 => 30,
        50 => 50,
        _ => 20,
    };

    private static int NormalizeConcurrency(int value) => Math.Clamp(value, 1, 8);

    private static int NormalizeRetryCount(int value) => Math.Clamp(value, 1, 5);

    private static string NormalizeDirectoryLayout(string? value) => value switch
    {
        DirectoryLayoutJmCompatible => DirectoryLayoutJmCompatible,
        _ => DirectoryLayoutOrganized,
    };

    internal sealed record UserPreferences
    {
        public string StorageRoot { get; set; } = string.Empty;
        public string Theme { get; set; } = SystemTheme;
        public string ChapterSelectionMode { get; set; } = SelectNone;
        public bool ExpandNavigationPane { get; set; } = true;
        public string DefaultReaderMode { get; set; } = ReaderPaged;
        public int DefaultStripZoomPercent { get; set; } = DefaultStripZoom;
        public bool LibraryCompactList { get; set; }
        public string[]? ExternalLibraryRoots { get; set; }
        public int LibraryPageSize { get; set; } = 20;
        public int DownloadConcurrency { get; set; } = 3;
        public int ChapterRetryCount { get; set; } = 3;
        public string DownloadDirectoryLayout { get; set; } = DirectoryLayoutOrganized;
        public bool CheckUpdatesOnStartup { get; set; } = true;
        public int MaxConcurrentDownloadTasks { get; set; } = 2;
        public int DownloadSpeedLimitKbps { get; set; }
        public bool DownloadScheduleEnabled { get; set; }
        public bool ResumeDownloadsOnStartup { get; set; }
        public bool MinimizeToTray { get; set; }
        public bool NotifyDownloadBatches { get; set; }
        public bool FirstRunSetupCompleted { get; set; }
        public bool AutomaticBackupsEnabled { get; set; }
        public string? BatchImportHotKey { get; set; }
        public string DownloadScheduleTime { get; set; } = "02:00";
    }
}
