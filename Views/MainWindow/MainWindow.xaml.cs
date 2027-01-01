using Hanime1Downloader.CSharp.Models;
using Hanime1Downloader.CSharp.Services;
using Hanime1Downloader.CSharp.Views;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AppThemeService = Hanime1Downloader.CSharp.Services.AppTheme;

namespace Hanime1Downloader.CSharp;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private const string DefaultFavoritesFolder = "默认收藏夹";
    private static readonly string AppDataDir = AppPaths.DataDirectory;

    private static readonly string DownloadHistoryFilePath = AppPaths.DownloadHistoryFile;
    private static readonly string DownloadQueueFilePath = AppPaths.DownloadQueueFile;
    private static readonly string LegacyCookieCacheFilePath = AppPaths.LegacyCookieCacheFile;
    private static readonly string SettingsFilePath = AppPaths.SettingsFile;
    private static readonly JsonSerializerOptions FavoritesJsonOptions = new() { WriteIndented = true };

    private readonly AppState _appState = new();
    private readonly AppSettings _settings = new();
    private readonly SearchFilterOptions _searchFilters = new();
    private ObservableCollection<VideoSummary> _searchResults = [];
    private long _lastQueueSummaryUiTick;
    private readonly ObservableCollection<DownloadHistoryItem> _historyItems = [];
    private readonly HashSet<string> _historyVideoIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<HttpClient> _retiredHttpClients = [];
    private readonly ObservableCollection<DownloadQueueItem> _downloadQueue = [];
    private readonly Dictionary<string, ObservableCollection<VideoSummary>> _favoriteFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, VideoDetails> _videoDetailsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _videoDetailsCacheOrder = new();
    private const int VideoDetailsCacheMaxEntries = 200;
    private long _historyFileStateRefreshedAt;
    private readonly Dictionary<string, Task<VideoDetails?>> _videoDetailsInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _favoritesFilterTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly DispatcherTimer _historyFilterTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private ICollectionView? _favoritesView;
    private ICollectionView? _historyView;
    private CloudflareWindow? _cloudflareWindow;
    private HanimeApiClient? _apiClient;
    private DownloadService? _downloadService;
    private HttpClient? _httpClient;
    private VideoDetails? _currentDetails;
    private string? _currentDetailsVideoId;
    private CancellationTokenSource? _detailsLoadCancellationTokenSource;
    private bool _isSearching;
    private bool _isLoadingDetails;
    private bool _isDownloadingQueue;
    private int _detailsRequestVersion;
    private bool _isPauseRequested;
    private bool _hasPausedQueue;
    private int _operationSequence;
    private bool _isDragSelecting;
    private bool _dragSelectExtendSelection;
    private bool _queueCtrlSelectMode;
    private ListBox? _dragSelectList;
    private int _dragSelectStartIndex = -1;
    private Point _dragSelectStartPoint;
    private Point _queueDragStartPoint;
    private List<object> _dragSelectInitialItems = [];
    private DownloadQueueItem? _queueCtrlClickedItem;
    private List<DownloadQueueItem>? _queueDragItems;
    private CancellationTokenSource? _downloadQueueCancellationTokenSource;
    private readonly Dictionary<DownloadQueueItem, string> _activeDownloadTargets = new();
    private readonly Dictionary<DownloadQueueItem, CancellationTokenSource> _activeQueueItemCancellationTokenSources = [];
    private readonly Dictionary<DownloadQueueItem, CancellationTokenSource> _activeQueueItemLinkedCancellationTokenSources = [];
    private readonly HashSet<DownloadQueueItem> _reResolveItems = [];
    private TaskCompletionSource<bool> _downloadQueueChangedSignal = CreateDownloadQueueChangedSignal();
    private DownloadQueueItem? _currentQueueDownloadItem;
    private QueueRunSummaryState _queueRunSummaryState;
    private int _queueRunTotalCount;
    private int _queueRunCompletedCount;
    private int _queueRunFailedCount;
    private bool _queueRunSelectionOnly;
    private string _queueRunCurrentTitle = string.Empty;
    private double _queueRunCurrentProgress;
    private string _currentSearchKeyword = string.Empty;
    private int _currentPage = 1;
    private int _totalPages = 1;
    private readonly List<string> _startupWarnings = [];

    public event PropertyChangedEventHandler? PropertyChanged;
    public Visibility ShowListCoversVisibility => _settings.ShowListCovers ? Visibility.Visible : Visibility.Collapsed;
    public bool LargeSearchResultCovers => _settings.LargeSearchResultCovers;
    public int LeftVideoColumns => Math.Clamp(_settings.LeftVideoColumns, 2, 6);

    public MainWindow()
    {
        InitializeComponent();
        CustomWindowChrome.Attach(this, RootLayout, captionHeight: 32, MinimizeButton, MaximizeButton, CloseButton, MaximizeGlyph);
        DataContext = this;
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "5.0.0";
        Title = $"Hanime1视频工具 v{version}";
        _favoritesFilterTimer.Tick += (_, _) =>
        {
            _favoritesFilterTimer.Stop();
            _favoritesView?.Refresh();
        };
        _historyFilterTimer.Tick += (_, _) =>
        {
            _historyFilterTimer.Stop();
            _historyView?.Refresh();
        };
        _downloadQueueSaveTimer.Tick += DownloadQueueSaveTimer_OnTick;
        _inlinePositionSaveTimer.Tick += (_, _) => _ = SaveInlinePlaybackPositionAsync();
        InfoPanel.SizeChanged += (_, _) => UpdateInlineMediaStageSize();
        DetailTopScrollViewer.SizeChanged += (_, _) => UpdateInlineMediaStageSize();
        ResultsList.SelectionChanged += LeftVideoGridSelectionChanged;
        RelatedList.SelectionChanged += LeftVideoGridSelectionChanged;
        AuthorVideosList.SelectionChanged += LeftVideoGridSelectionChanged;
        InitializeCollections();
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private void InitializeCollections()
    {
        Directory.CreateDirectory(AppDataDir);
        LoadSettings();
        ApplySavedPaneRatios();
        InitializeDensityControls();
        ApplySearchResultCoverLayout();
        AppThemeService.Apply(Application.Current, _settings.ThemeMode);
        if (_settings.PersistDownloadQueue)
        {
            LoadDownloadQueue();
        }
        ResultsList.ItemsSource = _searchResults;
        AuthorVideosList.ItemsSource = _authorVideos;
        DownloadQueueList.ItemsSource = _downloadQueue;
        PreviewCoverButton.IsEnabled = false;
        ApplyVideoDetailsVisibility();
        ApplyFavoritesModeUi();
        UpdatePageNavigationUi();
        UpdateFilterSummaryUi();
        ResetQueueRunSummaryState();
        UpdateDownloadQueueControlUi();
        UpdateAuthorVideosPagingUi();
    }

    /// <summary>
    /// 收藏夹与下载历史改到窗口显示后再加载：这两份数据最大（历史可达 2000 条），
    /// 放到首屏渲染之后可以让窗口更快出现。
    /// </summary>
    private void LoadPersistedBrowsingData()
    {
        LoadFavorites();
        LoadDownloadHistory();
        HistoryList.ItemsSource = _historyItems;
        FavoritesFolderBox.ItemsSource = _favoriteFolders.Keys.ToList();
        FavoritesFolderBox.SelectedItem = GetCurrentDefaultFavoritesFolder();
        RefreshFavoritesView();
        RefreshHistoryView();
    }

    private void RestoreWindowBounds()
    {
        // 仅当保存的位置在可见屏幕范围内时恢复（防止显示器变更后窗口出现在屏幕外）。
        var left = _settings.WindowLeft;
        var top = _settings.WindowTop;
        var virtualBounds = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        if (left is double l && top is double t &&
            virtualBounds.Contains(new Point(l + 50, t + 20)))
        {
            Left = l;
            Top = t;
        }

        if (_settings.WindowWidth is double w && w >= 800 && _settings.WindowHeight is double h && h >= 600)
        {
            // 旧版可能保存过更矮/更窄的窗口；恢复时服从新布局的最小尺寸，保证全宽舞台下仍有可用的中间滚动区。
            Width = Math.Max(w, MinWidth);
            Height = Math.Max(h, MinHeight);
        }

        if (_settings.WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void SaveWindowBounds()
    {
        if (WindowState == WindowState.Normal)
        {
            _settings.WindowLeft = Left;
            _settings.WindowTop = Top;
            _settings.WindowWidth = Width;
            _settings.WindowHeight = Height;
        }
        else if (!RestoreBounds.IsEmpty &&
                 double.IsFinite(RestoreBounds.Left) && double.IsFinite(RestoreBounds.Top) &&
                 double.IsFinite(RestoreBounds.Width) && double.IsFinite(RestoreBounds.Height) &&
                 RestoreBounds.Width > 0 && RestoreBounds.Height > 0)
        {
            _settings.WindowLeft = RestoreBounds.Left;
            _settings.WindowTop = RestoreBounds.Top;
            _settings.WindowWidth = RestoreBounds.Width;
            _settings.WindowHeight = RestoreBounds.Height;
        }

        _settings.WindowState = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_isDownloadingQueue && _downloadQueue.Any(item => item.IsDownloading))
        {
            var result = MessageBox.Show(this, "下载进行中，确定退出？", "退出确认",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }

            // 优雅停止：取消队列运行并逐项取消进行中的下载（保留 .tmp 以便重启后续传）。
            _isPauseRequested = true;
            _downloadQueueCancellationTokenSource?.Cancel();
            foreach (var item in _downloadQueue.Where(item => item.IsDownloading))
            {
                CancelQueueItem(item);
            }
            _downloadService?.WaitForActiveWritesToClose(TimeSpan.FromMilliseconds(800));
        }

        _isWindowClosing = true;
        CancelStartupUpdateCheck();
        CancelSessionOperations();
        CancelPendingDetailsLoad();
        _cloudflareWindow?.ForceClose();
        _cloudflareWindow = null;
        foreach (var window in Application.Current.Windows.Cast<Window>().ToArray())
        {
            if (window != this && window.IsLoaded)
                window.Close();
        }

        try
        {
            PersistInlinePlaybackStateForClosing();
            SaveWindowBounds();
            SaveSettings();
        }
        catch (Exception ex)
        {
            LogError("settings", "退出时保存设置失败", ex);
        }
        _titleCopiedHintCts?.Cancel();
        _titleCopiedHintCts?.Dispose();
        _titleCopiedHintCts = null;

        FlushDownloadQueueOnClosing();
        if (!_settings.PersistDownloadQueue)
        {
            foreach (var item in _downloadQueue)
                DeleteQueueItemTemporaryFile(item);
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        RestoreWindowBounds();
        LoadPersistedBrowsingData();
        _ = CheckForUpdatesOnStartupAsync();
        _startupSessionTask = RestoreStartupSessionAsync(_startupSessionCancellation.Token);
        var startupStatus = await _startupSessionTask;
        if (_isWindowClosing) return;
        if (!_startupSessionCancellation.IsCancellationRequested)
        {
            ApplyStartupWarnings(startupStatus);
            await SyncAccountFavoritesOnStartupAsync();
        }

        // 孤儿临时文件清理：只删 7 天前且不被当前队列引用的 .tmp/.hls。
        // 引用集合在 UI 线程构建（ObservableCollection 非线程安全），扫描放到后台线程。
        string directory;
        HashSet<string> referenced;
        try
        {
            directory = EnsureDownloadDirectory();
            referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in _downloadQueue)
            {
                if (string.IsNullOrWhiteSpace(item.TargetPath))
                {
                    continue;
                }

                try
                {
                    var temporaryPath = DownloadPathGuard.EnsureWithinDirectory(directory, item.TargetPath) + ".tmp";
                    referenced.Add(temporaryPath);
                    referenced.Add(DownloadService.GetResumeMetadataPath(temporaryPath));
                }
                catch
                {
                    // 路径非法则跳过，不参与引用集合。
                }
            }
        }
        catch (Exception ex)
        {
            LogError("download", "孤儿临时文件清理准备失败", ex);
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                CleanupOrphanTemporaryFiles(directory, referenced);
            }
            catch (Exception ex)
            {
                LogError("download", "孤儿临时文件清理失败", ex);
            }
        });
    }

    private void CleanupOrphanTemporaryFiles(string directory, HashSet<string> referenced)
    {
        var cutoff = DateTime.Now.AddDays(-7);
        var pendingDirs = new Stack<string>();
        pendingDirs.Push(directory);

        while (pendingDirs.Count > 0)
        {
            var currentDir = pendingDirs.Pop();
            IEnumerable<string> files;
            IEnumerable<string> subDirs;
            try
            {
                files = Directory.EnumerateFiles(currentDir, "*.tmp", SearchOption.TopDirectoryOnly).ToList();
                subDirs = Directory.EnumerateDirectories(currentDir, "*", SearchOption.TopDirectoryOnly).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogInfo("download", $"孤儿临时目录扫描跳过: {currentDir}; {ex.Message}");
                continue;
            }

            foreach (var tmp in files)
            {
                if (referenced.Contains(tmp))
                {
                    continue;
                }

                try
                {
                    if ((File.GetAttributes(tmp) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    if (File.GetLastWriteTime(tmp) < cutoff)
                    {
                        File.Delete(tmp);
                        var metaPath = DownloadService.GetResumeMetadataPath(tmp);
                        if (File.Exists(metaPath))
                        {
                            try { File.Delete(metaPath); } catch { }
                        }
                        LogInfo("download", $"已清理孤儿临时文件: {tmp}");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LogInfo("download", $"孤儿临时文件清理跳过: {tmp}; {ex.Message}");
                }
            }

            foreach (var subDir in subDirs)
            {
                try
                {
                    if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    if (subDir.EndsWith(".hls", StringComparison.OrdinalIgnoreCase))
                    {
                        var basePath = subDir[..^4];
                        if (referenced.Contains(basePath + ".tmp"))
                        {
                            continue;
                        }

                        if (Directory.GetLastWriteTime(subDir) < cutoff)
                        {
                            Directory.Delete(subDir, recursive: true);
                            LogInfo("download", $"已清理孤儿 HLS 目录: {subDir}");
                        }
                    }
                    else
                    {
                        // 递归扫描多级命名规则（如 {author}\...）下的子目录，但不深入 *.hls 内部。
                        pendingDirs.Push(subDir);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LogInfo("download", $"孤儿 HLS 目录清理跳过: {subDir}; {ex.Message}");
                }
            }
        }
    }


    private CancellationTokenSource? _titleCopiedHintCts;

    private async void SettingsButton_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new SettingsDialog(_settings, BindAccountInBrowserAsync) { Owner = this };
            if (dialog.ShowDialog() != true)
            {
                // 绑定账号时 WebView2 会话与磁盘 Cookie 已切换至新账号；即使取消其余设置，也需同步账号身份避免设置与会话割裂。
                if (dialog.AccountBindingChanged && dialog.BoundAccountIdentity is { } boundIdentity)
                {
                    _settings.AccountEmail = boundIdentity.Email;
                    _settings.AccountUserId = boundIdentity.UserId;
                    _settings.AccountUserName = boundIdentity.UserName;
                    SaveSettings();
                    if (IsAccountFavoritesMode)
                    {
                        await SyncAccountFavoritesAsync();
                    }
                    else
                    {
                        var label = string.IsNullOrWhiteSpace(boundIdentity.UserName) ? boundIdentity.Email : boundIdentity.UserName;
                        StatusText.Text = $"账号已更新为 {label}（其余设置未保存）。";
                    }
                }
                return;
            }

            var oldSiteHost = SiteSessionContext.NormalizeHost(_settings.SiteHost);
            var newSiteHost = SiteSessionContext.NormalizeHost(dialog.Settings.SiteHost);
            var siteChanged = !string.Equals(oldSiteHost, newSiteHost, StringComparison.OrdinalIgnoreCase);
            var oldMaxRetries = _settings.MaxRetries;
            if (siteChanged) CancelSessionOperations();
            var oldPersistQueue = _settings.PersistDownloadQueue;
            var oldLargeSearchResultCovers = _settings.LargeSearchResultCovers;
            var oldFavoritesMode = _settings.FavoritesMode;
            var oldAccountUserId = _settings.AccountUserId;
            var oldAccountEmail = _settings.AccountEmail;
            var accountRebound = dialog.AccountBindingChanged;
            _settings.DownloadPath = dialog.Settings.DownloadPath;
            _settings.FileNamingRule = dialog.Settings.FileNamingRule;
            _settings.ShowListCovers = dialog.Settings.ShowListCovers;
            _settings.LargeSearchResultCovers = dialog.Settings.LargeSearchResultCovers;
            _settings.FavoritesMode = dialog.Settings.FavoritesMode;
            _settings.AccountEmail = dialog.Settings.AccountEmail;
            _settings.AccountUserId = dialog.Settings.AccountUserId;
            _settings.AccountUserName = dialog.Settings.AccountUserName;
            _settings.ThemeMode = AppThemeService.Normalize(dialog.Settings.ThemeMode);
            _settings.DefaultQuality = dialog.Settings.DefaultQuality;
            _settings.SiteHost = newSiteHost;
            _settings.CustomSiteHosts = dialog.Settings.CustomSiteHosts.ToList();
            _settings.PersistDownloadQueue = dialog.Settings.PersistDownloadQueue;
            _settings.MaxConcurrentDownloads = Math.Clamp(dialog.Settings.MaxConcurrentDownloads, 1, 3);
            _settings.MaxRetries = Math.Clamp(dialog.Settings.MaxRetries, 0, 8);
            _settings.VideoDetailsVisibility = dialog.Settings.VideoDetailsVisibility;
            AppThemeService.Apply(Application.Current, _settings.ThemeMode);
            SaveSettings();
            _videoDetailsCache.Clear();
            _videoDetailsCacheOrder.Clear();
            _videoDetailsInFlight.Clear();
            RefreshFavoritesView();
            ApplyVideoDetailsVisibility();
            ApplySearchResultCoverLayout();
            OnPropertyChanged(nameof(ShowListCoversVisibility));
            ApplyListCoverSettingChange(oldLargeSearchResultCovers);
            var favoritesModeChanged = !string.Equals(oldFavoritesMode, _settings.FavoritesMode, StringComparison.OrdinalIgnoreCase);
            if (favoritesModeChanged)
            {
                CancelPendingAccountSync();
                ReloadFavoritesForCurrentMode();
                ApplyFavoritesModeUi();
            }

            if (siteChanged)
            {
                _cloudflareWindow?.ForceClose();
                _cloudflareWindow = null;
                _apiClient = null;
                _downloadService = null;
                _accountService = null;
                _accountServiceSiteHost = string.Empty;

                var cachedCookies = LoadCookieCache().ToList();
                _appState.Cookies = cachedCookies;
                _appState.CookieHeader = new CookieSessionBridge(_settings.SiteHost).BuildCookieHeader(cachedCookies);
                _appState.BrowserVersion = string.Empty;
                InitSessionWithoutCf(cachedCookies, _appState.BrowserVersion);
                RebuildHistoryVideoIds();
                RefreshDownloadedFlags();

                if (cachedCookies.Count > 0)
                {
                    if (IsAccountFavoritesMode)
                    {
                        await SyncCachedCookiesToBrowserAsync(cachedCookies);
                    }
                    else
                    {
                        _ = SyncCachedCookiesToBrowserAsync(cachedCookies);
                    }
                    StatusText.Text = $"站点已切换为 {_settings.SiteHost}，已同步对应站点的 Cookie 缓存。";
                }
                else
                {
                    StatusText.Text = $"站点已切换为 {_settings.SiteHost}，当前站点没有可用 Cookie 缓存。";
                }

                LogInfo("cloudflare", $"站点切换为 {_settings.SiteHost}，读取对应 Cookie 缓存 {cachedCookies.Count} 个");
            }
            else if (oldMaxRetries != _settings.MaxRetries && _httpClient is not null)
            {
                // 仅修改重试次数时立即重建 DownloadService，无需重启或切站即生效。
                var sessionHost = _cloudflareWindow?.SessionBaseUri.Host ?? _settings.SiteHost;
                _downloadService = new DownloadService(_httpClient, sessionHost, CreateDownloadRetryPolicy());
                StatusText.Text = "设置已保存。";
            }
            else if (oldPersistQueue != _settings.PersistDownloadQueue)
            {
                if (_settings.PersistDownloadQueue)
                {
                    StatusText.Text = "设置已保存，后续会保留下载队列。";
                }
                else
                {
                    StatusText.Text = "设置已保存，关闭程序后将不再保留下载队列。";
                }
            }
            else
            {
                StatusText.Text = "设置已保存。";
            }

            if (oldPersistQueue != _settings.PersistDownloadQueue &&
                !await TrySaveDownloadQueueAsync("queue", "保存队列保留设置失败"))
                StatusText.Text = "设置已保存，但更新队列文件失败。";

            var accountBindingChanged =
                !string.Equals(oldAccountUserId, _settings.AccountUserId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(oldAccountEmail, _settings.AccountEmail, StringComparison.OrdinalIgnoreCase);
            if (IsAccountFavoritesMode)
            {
                if (accountBindingChanged || accountRebound)
                {
                    ReloadFavoritesForCurrentMode();
                    await SyncAccountFavoritesAsync();
                }
                else if (favoritesModeChanged && !_hasAccountFavoritesCache)
                {
                    await SyncAccountFavoritesAsync();
                }
            }
        }
        catch (Exception ex)
        {
            HandleUiActionError("settings", "保存设置失败", ex);
        }
    }

    private void FavoritesList_OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        ShowVideoListContextMenu(FavoritesList, e.GetPosition(FavoritesList), isFavoriteList: true);
    }

    private void LoadSettings()
    {
        if (!File.Exists(SettingsFilePath))
        {
            SaveSettings();
            return;
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsFilePath));
            if (loaded is null)
            {
                return;
            }

            _settings.DownloadPath = ResolveDownloadPath(loaded.DownloadPath);
            _settings.FileNamingRule = string.IsNullOrWhiteSpace(loaded.FileNamingRule) ? _settings.FileNamingRule : loaded.FileNamingRule;
            _settings.ShowListCovers = loaded.ShowListCovers;
            _settings.LargeSearchResultCovers = loaded.LargeSearchResultCovers;
            _settings.FavoritesMode = string.Equals(loaded.FavoritesMode, AppSettings.AccountFavoritesMode, StringComparison.OrdinalIgnoreCase)
                ? AppSettings.AccountFavoritesMode
                : AppSettings.LocalFavoritesMode;
            _settings.AccountEmail = loaded.AccountEmail?.Trim() ?? string.Empty;
            _settings.AccountUserId = loaded.AccountUserId?.Trim() ?? string.Empty;
            _settings.AccountUserName = loaded.AccountUserName?.Trim() ?? string.Empty;
            _settings.DefaultQuality = loaded.DefaultQuality is "highest" or "lowest" or "720" or "480"
                ? loaded.DefaultQuality
                : _settings.DefaultQuality;
            _settings.ThemeMode = AppThemeService.Normalize(loaded.ThemeMode);
            _settings.SiteHost = SiteSessionContext.NormalizeHost(loaded.SiteHost, _settings.SiteHost);
            _settings.CustomSiteHosts = loaded.CustomSiteHosts?.Where(host => !string.IsNullOrWhiteSpace(host)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
            _settings.PersistDownloadQueue = loaded.PersistDownloadQueue;
            _settings.MaxConcurrentDownloads = Math.Clamp(loaded.MaxConcurrentDownloads, 1, 3);
            _settings.MaxRetries = Math.Clamp(loaded.MaxRetries, 0, 8);
            if (!DownloadNaming.TryValidate(_settings.FileNamingRule, out var namingError))
            {
                _settings.FileNamingRule = "{title}_{videoId}";
                AddStartupWarning($"文件命名规则无效（{namingError}），已重置为 {{title}}_{{videoId}}");
            }
            _settings.SearchHistory = loaded.SearchHistory?
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(20)
                .ToList() ?? [];
            _settings.WindowLeft = loaded.WindowLeft is double wl && double.IsFinite(wl) ? wl : null;
            _settings.WindowTop = loaded.WindowTop is double wt && double.IsFinite(wt) ? wt : null;
            _settings.WindowWidth = loaded.WindowWidth is double ww && double.IsFinite(ww) && ww >= 800 ? ww : null;
            _settings.WindowHeight = loaded.WindowHeight is double wh && double.IsFinite(wh) && wh >= 600 ? wh : null;
            _settings.WindowState = loaded.WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            _settings.WorkspaceLeftRatio = loaded.WorkspaceLeftRatio is >= 0.15 and <= 0.70
                ? loaded.WorkspaceLeftRatio
                : _settings.WorkspaceLeftRatio;
            _settings.RightBottomRatio = loaded.RightBottomRatio is >= 0.05 and <= 0.55
                ? loaded.RightBottomRatio
                : _settings.RightBottomRatio;
            _settings.LeftVideoColumns = loaded.LeftVideoColumns is >= 2 and <= 6
                ? loaded.LeftVideoColumns
                : _settings.LeftVideoColumns;
            _settings.IgnoredStartupUpdateVersion = string.IsNullOrWhiteSpace(loaded.IgnoredStartupUpdateVersion)
                ? null
                : loaded.IgnoredStartupUpdateVersion.Trim();
            _settings.VideoDetailsVisibility = loaded.VideoDetailsVisibility ?? _settings.VideoDetailsVisibility;
            _settings.PlayerWindow = loaded.PlayerWindow ?? _settings.PlayerWindow;
        }
        catch (Exception ex)
        {
            LogError("startup", $"读取设置失败: {SettingsFilePath}", ex);
            AddStartupWarning("设置读取失败，已使用默认设置");
        }
    }

    private static string ResolveDownloadPath(string? configuredPath)
    {
        var normalized = string.IsNullOrWhiteSpace(configuredPath) ? string.Empty : configuredPath.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return AppSettings.DefaultDownloadPath;
        }

        try
        {
            var fullPath = Path.GetFullPath(normalized);
            var legacyAppDataPath = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Hanime1Downloader", "Downloads"));
            if (string.Equals(fullPath, legacyAppDataPath, StringComparison.OrdinalIgnoreCase))
            {
                return AppSettings.DefaultDownloadPath;
            }

            // 中间版本曾把默认下载目录放到 %LOCALAPPDATA%\Hanime1Downloader.CSharp\Downloads，
            // 现在默认改为 exe 目录\Downloads，旧值一并视为默认。
            var legacyLocalAppDataPath = Path.GetFullPath(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppPaths.AppFolderName,
                "Downloads"));
            if (string.Equals(fullPath, legacyLocalAppDataPath, StringComparison.OrdinalIgnoreCase))
            {
                return AppSettings.DefaultDownloadPath;
            }

            return fullPath;
        }
        catch
        {
            return AppSettings.DefaultDownloadPath;
        }
    }

    private string GetCookieCacheFilePath()
    {
        return AppPaths.CookieCacheFile(_settings.SiteHost);
    }

    private IReadOnlyList<BrowserCookieRecord> LoadCookieCache()
    {
        var sitePath = GetCookieCacheFilePath();
        if (File.Exists(sitePath))
        {
            try
            {
                return JsonSerializer.Deserialize<List<BrowserCookieRecord>>(File.ReadAllText(sitePath)) ?? [];
            }
            catch (Exception ex)
            {
                LogError("startup", $"读取 Cookie 缓存失败: {sitePath}", ex);
                AddStartupWarning("Cookie 缓存读取失败，已忽略当前站点缓存");
                return [];
            }
        }

        if (!File.Exists(LegacyCookieCacheFilePath))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<BrowserCookieRecord>>(File.ReadAllText(LegacyCookieCacheFilePath)) ?? [];
        }
        catch (Exception ex)
        {
            LogError("startup", $"读取旧版 Cookie 缓存失败: {LegacyCookieCacheFilePath}", ex);
            AddStartupWarning("旧版 Cookie 缓存读取失败，已忽略旧缓存");
            return [];
        }
    }

    private void SaveSettings()
    {
        NormalizePlayerWindowSettings();
        AtomicFile.WriteAllText(SettingsFilePath, JsonSerializer.Serialize(_settings, FavoritesJsonOptions));
    }

    private void NormalizePlayerWindowSettings()
    {
        var state = _settings.PlayerWindow;
        state.Width = NormalizeFiniteOrDefault(state.Width, 920);
        state.Height = NormalizeFiniteOrDefault(state.Height, 620);
        state.Left = NormalizeFiniteOrNull(state.Left);
        state.Top = NormalizeFiniteOrNull(state.Top);
        if (!Enum.IsDefined(state.WindowState))
        {
            state.WindowState = WindowState.Normal;
        }

        // 清掉 settings.json 里可能被手工改坏的进度值（空 key / NaN / 负数）。
        foreach (var key in state.PlaybackPositions
                     .Where(pair => string.IsNullOrWhiteSpace(pair.Key) || !double.IsFinite(pair.Value) || pair.Value <= 0)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            state.PlaybackPositions.Remove(key);
        }
    }

    private static double NormalizeFiniteOrDefault(double value, double fallback)
    {
        return double.IsFinite(value) && value > 0 ? value : fallback;
    }

    private static double? NormalizeFiniteOrNull(double? value)
    {
        return value.HasValue && double.IsFinite(value.Value) ? value.Value : null;
    }

    private string CreateOperationId(string prefix)
    {
        return $"{prefix}-{Interlocked.Increment(ref _operationSequence):D6}";
    }

    private void LogInfo(string category, string message)
    {
        AppLogger.Info(category, message);
    }

    private void LogInfoThrottled(string category, string message, TimeSpan interval)
    {
        AppLogger.InfoThrottled(category, message, interval);
    }

    private void LogError(string category, string message, Exception? ex = null)
    {
        AppLogger.Error(category, message, ex);
    }

    private void HandleUiActionError(string category, string fallbackMessage, Exception ex)
    {
        LogError(category, fallbackMessage, ex);
        StatusText.Text = string.IsNullOrWhiteSpace(ex.Message) ? fallbackMessage : $"{fallbackMessage}: {ex.Message}";
    }

    private void AddStartupWarning(string message)
    {
        if (!_startupWarnings.Contains(message, StringComparer.Ordinal))
        {
            _startupWarnings.Add(message);
        }
    }

    private void ApplyStartupWarnings(string fallbackStatus)
    {
        StatusText.Text = _startupWarnings.Count == 0 ? fallbackStatus : string.Join("；", _startupWarnings);
    }

    private Dictionary<string, List<VideoSummary>> ParseFavoriteImport(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, List<VideoSummary>>(StringComparer.OrdinalIgnoreCase)
            {
                [DefaultFavoritesFolder] = []
            };
        }

        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind switch
        {
            JsonValueKind.Array => new Dictionary<string, List<VideoSummary>>(StringComparer.OrdinalIgnoreCase)
            {
                [DefaultFavoritesFolder] = ParseFavoriteVideos(document.RootElement)
            },
            JsonValueKind.Object => ParseFavoriteFolders(document.RootElement),
            _ => throw new InvalidOperationException("收藏夹文件格式不支持。")
        };
    }

    private Dictionary<string, List<VideoSummary>> ParseFavoriteFolders(JsonElement root)
    {
        var folders = new Dictionary<string, List<VideoSummary>>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var folderName = string.IsNullOrWhiteSpace(property.Name) ? DefaultFavoritesFolder : property.Name.Trim();
            folders[folderName] = ParseFavoriteVideos(property.Value);
        }

        if (folders.Count == 0)
        {
            folders[DefaultFavoritesFolder] = [];
        }

        return folders;
    }

    private static string ReadJsonString(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString()?.Trim() ?? string.Empty;
            }
        }

        return string.Empty;
    }

    private string? PromptForFolderName(string title, string prompt, string? defaultValue = null)
    {
        var dialog = new InputDialog(title, prompt, defaultValue) { Owner = this };
        return dialog.ShowDialog() == true ? dialog.InputText.Trim() : null;
    }

    private void ApplySearchResultCoverLayout()
    {
        // 搜索结果固定使用大封面卡片；旧版“大封面”开关仅保留用于兼容既有设置文件。
        OnPropertyChanged(nameof(LargeSearchResultCovers));
    }

    private void ApplyListCoverSettingChange(bool previousLargeSearchResultCovers)
    {
        // 搜索结果、相关视频与作者作品始终显示封面卡片，不受收藏夹缩略图开关影响。
        ResetSearchResultCoverImages();
        PrimeSearchResultThumbnails();
        PrimeCardThumbnails(GetCurrentRelatedVideos());
        PrimeCardThumbnails(_authorVideos);

        if (!_settings.ShowListCovers)
        {
            return;
        }

        PrimeThumbnails(_favoriteFolders.Values.SelectMany(items => items));
    }

    private void ResetSearchResultCoverImages()
    {
        foreach (var summary in _searchResults)
        {
            summary.CoverImage = null;
        }
    }

    private IReadOnlyList<VideoSummary> GetCurrentRelatedVideos()
    {
        return RelatedList.ItemsSource as IReadOnlyList<VideoSummary>
            ?? (RelatedList.ItemsSource as IEnumerable<VideoSummary>)?.ToList()
            ?? [];
    }

    private static void RestartFilterTimer(DispatcherTimer timer)
    {
        timer.Stop();
        timer.Start();
    }

    private int GetSearchResultThumbnailDecodeWidth()
    {
        return 420;
    }

    private void PrimeSearchResultThumbnails()
    {
        PrimeThumbnails(_searchResults, useLargeSearchResultCover: true, ignoreListCoverSetting: true);
    }

    private void PrimeCardThumbnails(IEnumerable<VideoSummary> items)
    {
        PrimeThumbnails(items, useLargeSearchResultCover: true, ignoreListCoverSetting: true);
    }

    private async Task PrimeThumbnailAsync(VideoSummary summary, bool useLargeSearchResultCover = false, bool ignoreListCoverSetting = false)
    {
        if ((!_settings.ShowListCovers && !ignoreListCoverSetting) || summary.CoverImage is not null || string.IsNullOrWhiteSpace(summary.CoverUrl))
        {
            return;
        }

        var decodePixelWidth = useLargeSearchResultCover
            ? GetSearchResultThumbnailDecodeWidth()
            : 160;
        var image = await ThumbnailCacheService.GetAsync(summary.CoverUrl, decodePixelWidth);
        var decodeWidthStillCurrent = !useLargeSearchResultCover ||
                                      decodePixelWidth == GetSearchResultThumbnailDecodeWidth();
        if (image is null || (!_settings.ShowListCovers && !ignoreListCoverSetting) || !decodeWidthStillCurrent)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if ((_settings.ShowListCovers || ignoreListCoverSetting) && decodeWidthStillCurrent)
                {
                    summary.CoverImage = image;
                }
            });
            return;
        }

        if ((_settings.ShowListCovers || ignoreListCoverSetting) && decodeWidthStillCurrent)
        {
            summary.CoverImage = image;
        }
    }

    private void PrimeThumbnails(IEnumerable<VideoSummary> items, bool useLargeSearchResultCover = false, bool ignoreListCoverSetting = false)
    {
        if (!_settings.ShowListCovers && !ignoreListCoverSetting)
        {
            return;
        }

        // 一次性加载全部封面（用户偏好）。缓存命中/磁盘缓存会挡住重复请求，
        // 并发由 ThumbnailCacheService 的 8 路信号量限制。
        foreach (var item in items)
        {
            _ = PrimeThumbnailAsync(item, useLargeSearchResultCover, ignoreListCoverSetting);
        }
    }

    private VideoSummary? ParseSummaryFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var query = uri.Query.TrimStart('?');
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var segments = pair.Split('=', 2);
                if (segments.Length == 2 && string.Equals(segments[0], "v", StringComparison.OrdinalIgnoreCase))
                {
                    var candidate = Uri.UnescapeDataString(segments[1]);
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        return new VideoSummary
                        {
                            VideoId = candidate,
                            Title = $"视频 {candidate}",
                            Url = $"https://{_settings.SiteHost}/watch?v={candidate}",
                            CoverUrl = string.Empty
                        };
                    }
                }
            }
        }

        if (!TryExtractDirectVideoId(url, out var videoId))
        {
            return null;
        }

        var sessionHost = _cloudflareWindow?.SessionBaseUri.Host ?? _settings.SiteHost;
        return new VideoSummary
        {
            VideoId = videoId,
            Title = $"视频 {videoId}",
            Url = $"https://{sessionHost}/watch?v={videoId}",
            CoverUrl = string.Empty
        };
    }

    private void QueueSourceInline_OnClick(object sender, RoutedEventArgs e)
    {
        if (_isLoadingDetails || sender is not FrameworkElement { Tag: VideoSource source })
        {
            return;
        }

        QueueVideoSource(source);
    }

    private void DownloadSourceInline_OnClick(object sender, RoutedEventArgs e)
    {
        if (_isLoadingDetails || sender is not FrameworkElement { Tag: VideoSource source })
        {
            return;
        }

        QueueVideoSource(source, startImmediately: true);
    }

    private void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private static string FormatBytes(long bytes)
    {
        var value = bytes;
        string[] units = ["B", "KB", "MB", "GB"];
        var size = (double)value;
        var unitIndex = 0;
        while (size >= 1024 && unitIndex < units.Length - 1)
        {
            size /= 1024;
            unitIndex++;
        }

        return $"{size:0.##} {units[unitIndex]}";
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1)
        {
            return $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
        }

        return $"{duration.Minutes:00}:{duration.Seconds:00}";
    }
}
