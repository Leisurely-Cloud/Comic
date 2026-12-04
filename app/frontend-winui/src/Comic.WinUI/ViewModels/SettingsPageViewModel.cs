using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Comic.WinUI.Models;
using Comic.WinUI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Comic.WinUI.ViewModels;

public partial class SettingsPageViewModel : ObservableObject
{
    private readonly BackendClient _backendClient;
    private readonly ApplicationSettingsService _applicationSettings;
    private readonly ShellViewModel _shellViewModel;
    private readonly SearchHistoryService _searchHistoryService;
    private readonly AppUpdateService _appUpdateService;

    public SettingsPageViewModel(
        BackendClient backendClient,
        ApplicationSettingsService applicationSettings,
        ShellViewModel shellViewModel,
        SearchHistoryService searchHistoryService,
        AppUpdateService? appUpdateService = null)
    {
        _backendClient = backendClient;
        _applicationSettings = applicationSettings;
        _shellViewModel = shellViewModel;
        _searchHistoryService = searchHistoryService;
        _appUpdateService = appUpdateService ?? new AppUpdateService();
    }

    public IReadOnlyList<SettingOption> ThemeOptions { get; } =
    [
        new(ApplicationSettingsService.SystemTheme, "跟随系统"),
        new(ApplicationSettingsService.LightTheme, "浅色"),
        new(ApplicationSettingsService.DarkTheme, "深色"),
    ];

    public IReadOnlyList<SettingOption> ChapterSelectionOptions { get; } =
    [
        new(ApplicationSettingsService.SelectNone, "默认不选择"),
        new(ApplicationSettingsService.SelectLatest, "默认选择最新一章"),
        new(ApplicationSettingsService.SelectAll, "默认全选"),
    ];

    public IReadOnlyList<SettingOption> DownloadDirectoryLayoutOptions { get; } =
    [
        new(ApplicationSettingsService.DirectoryLayoutOrganized, "应用整理格式"),
        new(ApplicationSettingsService.DirectoryLayoutJmCompatible, "JM 兼容格式"),
    ];

    public IReadOnlyList<SettingOption> ReaderModeOptions { get; } =
    [
        new(ApplicationSettingsService.ReaderPaged, "单页模式"),
        new(ApplicationSettingsService.ReaderStrip, "条漫模式"),
    ];

    public IReadOnlyList<SettingOption> LibraryPageSizeOptions { get; } =
    [
        new("10", "每页 10 部"),
        new("20", "每页 20 部"),
        new("30", "每页 30 部"),
        new("50", "每页 50 部"),
    ];

    public IReadOnlyList<SettingOption> ConcurrencyOptions { get; } =
    [
        new("1", "1 张"),
        new("2", "2 张"),
        new("3", "3 张"),
        new("4", "4 张"),
        new("5", "5 张"),
        new("6", "6 张"),
        new("8", "8 张"),
    ];

    public IReadOnlyList<SettingOption> ChapterRetryOptions { get; } =
    [
        new("1", "1 次"),
        new("2", "2 次"),
        new("3", "3 次"),
        new("4", "4 次"),
        new("5", "5 次"),
    ];

    public IReadOnlyList<SettingOption> MaxTaskOptions { get; } =
    [
        new("1", "1 个任务"), new("2", "2 个任务"), new("3", "3 个任务"),
        new("4", "4 个任务"), new("5", "5 个任务"), new("6", "6 个任务"),
        new("7", "7 个任务"), new("8", "8 个任务"),
    ];

    public IReadOnlyList<SettingOption> SpeedLimitOptions { get; } =
    [
        new("0", "不限速"), new("512", "512 KB/s"), new("1024", "1 MB/s"),
        new("2048", "2 MB/s"), new("5120", "5 MB/s"), new("10240", "10 MB/s"),
    ];

    [ObservableProperty]
    public partial string StorageRoot { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string BackendType { get; set; } = "C# 进程内服务";

    [ObservableProperty]
    public partial string SupportedSites { get; set; } = SiteCatalog.DisplayName;

    [ObservableProperty]
    public partial string SettingsError { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SaveStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSaving { get; set; }

    [ObservableProperty]
    public partial bool IsDataMaintenanceBusy { get; set; }

    [ObservableProperty]
    public partial string DataMaintenanceStatus { get; set; } = string.Empty;

    internal void RefreshQuickSetupChoices()
    {
        StorageRoot = _applicationSettings.StorageRoot;
        SelectedMaxDownloadTasks = MaxTaskOptions.First(option => option.Key == _applicationSettings.MaxConcurrentDownloadTasks.ToString());
        OnPropertyChanged(nameof(NotifyDownloadBatches));
        OnPropertyChanged(nameof(DownloadNotificationStateText));
        SettingsError = string.Empty;
        SaveStatus = "快速设置已保存。";
    }

    public bool AutomaticBackupsEnabled
    {
        get => _applicationSettings.AutomaticBackupsEnabled;
        set
        {
            try { _applicationSettings.UpdateAutomaticBackups(value); }
            catch (Exception ex) { DataMaintenanceStatus = $"保存自动备份设置失败：{ex.Message}"; }
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutomaticBackupStateText));
        }
    }

    public string AutomaticBackupStateText => AutomaticBackupsEnabled ? "开" : "关";
    public string MinimizeToTrayStateText => MinimizeToTray ? "开" : "关";
    public string DownloadNotificationStateText => NotifyDownloadBatches ? "开" : "关";
    public string DownloadScheduleStateText => DownloadScheduleEnabled ? "开" : "关";

    public bool MinimizeToTray
    {
        get => _applicationSettings.MinimizeToTray;
        set
        {
            try { _applicationSettings.UpdateMinimizeToTray(value); }
            catch (Exception ex) { SettingsError = $"保存托盘设置失败：{ex.Message}"; }
            OnPropertyChanged();
            OnPropertyChanged(nameof(MinimizeToTrayStateText));
        }
    }

    public bool NotifyDownloadBatches
    {
        get => _applicationSettings.NotifyDownloadBatches;
        set
        {
            try { _applicationSettings.UpdateNotifyDownloadBatches(value); }
            catch (Exception ex) { SettingsError = $"保存通知设置失败：{ex.Message}"; }
            OnPropertyChanged();
            OnPropertyChanged(nameof(DownloadNotificationStateText));
        }
    }

    public bool ResumeDownloadsOnStartup
    {
        get => _applicationSettings.ResumeDownloadsOnStartup;
        set
        {
            _applicationSettings.UpdateResumeDownloadsOnStartup(value);
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    public partial string JmUsername { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsJmLoggedIn { get; set; }

    [ObservableProperty]
    public partial bool IsJmLoggingIn { get; set; }

    [ObservableProperty]
    public partial bool RememberJmLogin { get; set; } = true;

    [ObservableProperty]
    public partial string JmAccountDisplayName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string JmAccountSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string JmLoginStatus { get; set; } = string.Empty;

    public bool ShowJmLoginForm => !IsJmLoggedIn;

    partial void OnIsJmLoggedInChanged(bool value) => OnPropertyChanged(nameof(ShowJmLoginForm));

    [ObservableProperty]
    public partial SettingOption? SelectedTheme { get; set; }

    [ObservableProperty]
    public partial SettingOption? SelectedChapterSelection { get; set; }

    [ObservableProperty]
    public partial bool ExpandNavigationPane { get; set; }

    public string NavigationPaneStateText => ExpandNavigationPane ? "开" : "关";

    partial void OnExpandNavigationPaneChanged(bool value) =>
        OnPropertyChanged(nameof(NavigationPaneStateText));

    [ObservableProperty]
    public partial SettingOption? SelectedReaderMode { get; set; }

    [ObservableProperty]
    public partial double DefaultStripZoomPercent { get; set; } = ApplicationSettingsService.DefaultStripZoom;

    [ObservableProperty]
    public partial SettingOption? SelectedLibraryPageSize { get; set; }

    [ObservableProperty]
    public partial SettingOption? SelectedConcurrency { get; set; }

    [ObservableProperty]
    public partial SettingOption? SelectedChapterRetryCount { get; set; }

    [ObservableProperty]
    public partial SettingOption? SelectedDownloadDirectoryLayout { get; set; }

    [ObservableProperty] public partial SettingOption? SelectedMaxDownloadTasks { get; set; }
    [ObservableProperty] public partial SettingOption? SelectedSpeedLimit { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadScheduleStateText))]
    public partial bool DownloadScheduleEnabled { get; set; }
    [ObservableProperty] public partial TimeSpan DownloadScheduleTime { get; set; } = TimeSpan.FromHours(2);

    [ObservableProperty]
    public partial bool CheckUpdatesOnStartup { get; set; }

    public string AppVersionText => $"当前版本 v{_appUpdateService.CurrentVersion}";

    [ObservableProperty]
    public partial string AppUpdateStatus { get; set; } = "尚未检查更新。点击“立即检查”获取最新版本信息。";

    [ObservableProperty]
    public partial string AppUpdateNotes { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasAppUpdateNotes { get; set; }

    [ObservableProperty]
    public partial bool IsCheckingAppUpdate { get; set; }

    [ObservableProperty]
    public partial double AppUpdateDownloadProgress { get; set; }

    [ObservableProperty]
    public partial bool IsDownloadingAppUpdate { get; set; }

    [ObservableProperty]
    public partial bool CanDownloadAppUpdate { get; set; }

    private AppUpdateInfo? _availableUpdate;

    public string DefaultStripZoomText => $"{DefaultStripZoomPercent:0}%";

    partial void OnDefaultStripZoomPercentChanged(double value) =>
        OnPropertyChanged(nameof(DefaultStripZoomText));

    [RelayCommand]
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var settings = await _backendClient.GetSettingsAsync(cancellationToken);
            StorageRoot = settings.StorageRoot;
            SupportedSites = SiteCatalog.DisplayName;
            SelectedTheme = ThemeOptions.First(option => option.Key == _applicationSettings.Theme);
            SelectedChapterSelection = ChapterSelectionOptions.First(
                option => option.Key == _applicationSettings.ChapterSelectionMode);
            ExpandNavigationPane = _applicationSettings.ExpandNavigationPane;
            SelectedReaderMode = ReaderModeOptions.First(option => option.Key == _applicationSettings.DefaultReaderMode);
            DefaultStripZoomPercent = _applicationSettings.DefaultStripZoomPercent;
            SelectedLibraryPageSize = LibraryPageSizeOptions.First(
                option => option.Key == _applicationSettings.LibraryPageSize.ToString());
            SelectedConcurrency = ConcurrencyOptions.FirstOrDefault(
                option => option.Key == _applicationSettings.DownloadConcurrency.ToString())
                ?? ConcurrencyOptions.First(option => option.Key == "3");
            SelectedChapterRetryCount = ChapterRetryOptions.FirstOrDefault(
                option => option.Key == _applicationSettings.ChapterRetryCount.ToString())
                ?? ChapterRetryOptions.First(option => option.Key == "3");
            SelectedDownloadDirectoryLayout = DownloadDirectoryLayoutOptions.First(
                option => option.Key == _applicationSettings.DownloadDirectoryLayout);
            SelectedMaxDownloadTasks = MaxTaskOptions.FirstOrDefault(option => option.Key == _applicationSettings.MaxConcurrentDownloadTasks.ToString()) ?? MaxTaskOptions[1];
            SelectedSpeedLimit = SpeedLimitOptions.FirstOrDefault(option => option.Key == _applicationSettings.DownloadSpeedLimitKbps.ToString()) ?? SpeedLimitOptions[0];
            DownloadScheduleEnabled = _applicationSettings.DownloadScheduleEnabled;
            DownloadScheduleTime = _applicationSettings.DownloadScheduleTime;
            CheckUpdatesOnStartup = _applicationSettings.CheckUpdatesOnStartup;
            SettingsError = string.Empty;
            SaveStatus = string.Empty;
            var accountState = await _backendClient.RestoreJmLoginAsync(cancellationToken);
            ApplyAccountState(accountState);
            RememberJmLogin = _backendClient.HasSavedJmLogin || !accountState.IsLoggedIn;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SettingsError = $"加载设置失败: {ex.Message}";
        }
    }

    public async Task LoginJmAsync(string password, CancellationToken cancellationToken = default)
    {
        IsJmLoggingIn = true;
        SettingsError = string.Empty;
        JmLoginStatus = string.Empty;
        try
        {
            var account = await _backendClient.LoginJmAsync(
                JmUsername,
                password,
                RememberJmLogin,
                cancellationToken);
            ApplyAccountState(new JmAccountState { IsLoggedIn = true, Account = account });
            JmLoginStatus = RememberJmLogin && _backendClient.HasSavedJmLogin
                ? "登录成功，已通过 Windows 凭据库保持登录。"
                : "登录成功，会话仅在本次运行期间有效。";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SettingsError = $"JM 登录失败: {ex.Message}";
        }
        finally
        {
            IsJmLoggingIn = false;
        }
    }

    [RelayCommand]
    private void LogoutJm()
    {
        _backendClient.LogoutJm();
        ApplyAccountState(new JmAccountState());
        JmLoginStatus = "已退出 JM 账号。";
    }

    private void ApplyAccountState(JmAccountState state)
    {
        IsJmLoggedIn = state.IsLoggedIn;
        var account = state.Account;
        JmAccountDisplayName = account?.Username ?? string.Empty;
        JmAccountSummary = account is null
            ? string.Empty
            : string.Join(" · ", new[]
            {
                string.IsNullOrWhiteSpace(account.LevelName) ? null : account.LevelName,
                $"收藏 {account.FavoriteCount}",
                $"金币 {account.Coin}",
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    [RelayCommand]
    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        IsSaving = true;
        SettingsError = string.Empty;
        SaveStatus = string.Empty;
        try
        {
            // 1. 保存所有常规设置(主题/分页/阅读器/下载参数),不受下载任务状态影响。
            _applicationSettings.UpdatePreferences(
                SelectedTheme?.Key ?? ApplicationSettingsService.SystemTheme,
                SelectedChapterSelection?.Key ?? ApplicationSettingsService.SelectNone,
                ExpandNavigationPane,
                SelectedReaderMode?.Key ?? ApplicationSettingsService.ReaderPaged,
                (int)Math.Round(DefaultStripZoomPercent),
                int.TryParse(SelectedLibraryPageSize?.Key, out var pageSize) ? pageSize : 20,
                int.TryParse(SelectedConcurrency?.Key, out var concurrency) ? concurrency : 3,
                int.TryParse(SelectedChapterRetryCount?.Key, out var retryCount) ? retryCount : 3,
                SelectedDownloadDirectoryLayout?.Key ?? ApplicationSettingsService.DirectoryLayoutOrganized);
            _applicationSettings.UpdateCheckUpdatesOnStartup(CheckUpdatesOnStartup);
            _applicationSettings.UpdateDownloadPlan(
                int.TryParse(SelectedMaxDownloadTasks?.Key, out var maxTasks) ? maxTasks : 2,
                int.TryParse(SelectedSpeedLimit?.Key, out var speedLimit) ? speedLimit : 0,
                DownloadScheduleEnabled,
                DownloadScheduleTime);

            // 2. 尝试更新下载目录。存在未结束的下载任务时会被拒绝,
            //    单独提示即可,不能因为目录更新失败而丢失其他设置。
            try
            {
                var settings = await _backendClient.UpdateSettingsAsync(
                    new SettingsUpdateRequest { StorageRoot = StorageRoot },
                    cancellationToken);
                StorageRoot = settings.StorageRoot;
                _shellViewModel.StorageRoot = StorageRoot;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                SettingsError = $"下载目录未更新: {ex.Message}";
            }

            _shellViewModel.IsNavigationPaneOpen = ExpandNavigationPane;
            SaveStatus = "设置已保存并立即生效。";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SettingsError = $"保存设置失败: {ex.Message}";
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private void Reset()
    {
        StorageRoot = ApplicationSettingsService.ResolveDefaultStorageRoot();
        SelectedTheme = ThemeOptions.First();
        SelectedChapterSelection = ChapterSelectionOptions.First();
        ExpandNavigationPane = true;
        SelectedReaderMode = ReaderModeOptions.First();
        DefaultStripZoomPercent = ApplicationSettingsService.DefaultStripZoom;
        SelectedLibraryPageSize = LibraryPageSizeOptions.First(option => option.Key == "20");
        SelectedConcurrency = ConcurrencyOptions.First(option => option.Key == "3");
        SelectedChapterRetryCount = ChapterRetryOptions.First(option => option.Key == "3");
        SelectedDownloadDirectoryLayout = DownloadDirectoryLayoutOptions.First(
            option => option.Key == ApplicationSettingsService.DirectoryLayoutOrganized);
        CheckUpdatesOnStartup = true;
        SelectedMaxDownloadTasks = MaxTaskOptions[1];
        SelectedSpeedLimit = SpeedLimitOptions[0];
        DownloadScheduleEnabled = false;
        DownloadScheduleTime = TimeSpan.FromHours(2);
        SettingsError = string.Empty;
        SaveStatus = "已恢复默认值，点击“保存设置”后生效。";
    }

    [RelayCommand]
    private void OpenStorageRoot()
    {
        try
        {
            Directory.CreateDirectory(StorageRoot);
            Process.Start(new ProcessStartInfo
            {
                FileName = StorageRoot,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SettingsError = $"打开下载目录失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenDataDirectory()
    {
        try
        {
            Directory.CreateDirectory(_applicationSettings.SettingsDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _applicationSettings.SettingsDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SettingsError = $"打开数据目录失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ClearSearchHistory()
    {
        _searchHistoryService.Clear();
        SettingsError = string.Empty;
        SaveStatus = "搜索记录已清空。";
    }

    [RelayCommand]
    private async Task ClearDownloadHistoryAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _backendClient.ClearDownloadHistoryAsync(cancellationToken);
            SettingsError = string.Empty;
            SaveStatus = "下载历史已清空，正在运行的任务不受影响。";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SettingsError = $"清空下载历史失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CheckAppUpdateAsync(CancellationToken cancellationToken = default)
    {
        IsCheckingAppUpdate = true;
        CanDownloadAppUpdate = false;
        AppUpdateStatus = "正在检查 GitHub Release...";
        try
        {
            _availableUpdate = await _appUpdateService.CheckAsync(cancellationToken);
            AppUpdateNotes = _availableUpdate.ReleaseNotes;
            HasAppUpdateNotes = !string.IsNullOrWhiteSpace(AppUpdateNotes);
            CanDownloadAppUpdate = _availableUpdate.IsUpdateAvailable && !string.IsNullOrWhiteSpace(_availableUpdate.AssetDownloadUrl);
            AppUpdateStatus = _availableUpdate.IsUpdateAvailable
                ? $"发现新版本 {_availableUpdate.LatestVersion}"
                : "已是最新版本。";
        }
        catch (Exception ex) { AppUpdateStatus = $"检查失败：{ex.Message}"; }
        finally { IsCheckingAppUpdate = false; }
    }

    [RelayCommand]
    private async Task DownloadAppUpdateAsync(CancellationToken cancellationToken = default)
    {
        if (_availableUpdate is null) return;
        CanDownloadAppUpdate = false;
        IsDownloadingAppUpdate = true;
        AppUpdateDownloadProgress = 0;
        try
        {
            var progress = new Progress<double>(value => AppUpdateDownloadProgress = value);
            var path = await _appUpdateService.DownloadInstallerAsync(_availableUpdate, progress, cancellationToken);
            AppUpdateStatus = $"安装包已下载：{path}。请手动运行，应用不会自动安装或重启。";
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
        catch (Exception ex) { AppUpdateStatus = $"下载失败：{ex.Message}"; CanDownloadAppUpdate = true; }
        finally { IsDownloadingAppUpdate = false; }
    }
}
