using Hanime1Downloader.CSharp.Models;
using Hanime1Downloader.CSharp.Services;
using Hanime1Downloader.CSharp.Views;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Windows;

namespace Hanime1Downloader.CSharp;

public partial class MainWindow
{
    private const string AccountFavoritesFolder = "账号收藏夹";
    private bool _startupAccountFavoritesSyncAttempted;
    private bool _hasAccountFavoritesCache;
    private bool _isAccountExpiredPromptOpen;
    private bool _startupAccountExpiredPrompted;
    private int _accountSyncVersion;
    private CancellationTokenSource? _accountSyncCancellation;
    private readonly SemaphoreSlim _accountFavoriteGate = new(1, 1);
    private HanimeAccountService? _accountService;
    private string _accountServiceSiteHost = string.Empty;

    private void CancelPendingAccountSync()
    {
        Interlocked.Increment(ref _accountSyncVersion);
        var cts = Interlocked.Exchange(ref _accountSyncCancellation, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private bool IsAccountFavoritesMode =>
        string.Equals(_settings.FavoritesMode, AppSettings.AccountFavoritesMode, StringComparison.OrdinalIgnoreCase);

    private string GetCurrentDefaultFavoritesFolder()
    {
        return IsAccountFavoritesMode ? AccountFavoritesFolder : DefaultFavoritesFolder;
    }

    private HanimeAccountService GetAccountService()
    {
        if (_accountService is not null &&
            string.Equals(_accountServiceSiteHost, _settings.SiteHost, StringComparison.OrdinalIgnoreCase))
        {
            return _accountService;
        }

        var browser = GetSessionWindow();
        _accountServiceSiteHost = _settings.SiteHost;
        _accountService = new HanimeAccountService(browser, _settings.SiteHost);
        return _accountService;
    }

    private void ApplyFavoritesModeUi()
    {
        var localVisibility = IsAccountFavoritesMode ? Visibility.Collapsed : Visibility.Visible;
        NewFavoriteFolderButton.Visibility = localVisibility;
        DeleteFavoriteFolderButton.Visibility = localVisibility;
        RenameFavoriteFolderButton.Visibility = localVisibility;
        RefreshFavoritesButton.Visibility = IsAccountFavoritesMode ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RefreshFavoritesButton_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await SyncAccountFavoritesAsync();
        }
        catch (Exception ex)
        {
            HandleUiActionError("favorites-account", "刷新账号收藏夹失败", ex);
        }
    }
    private bool TryEnsureLocalFavoritesMode()
    {
        if (!IsAccountFavoritesMode)
        {
            return true;
        }

        StatusText.Text = "账号同步模式不支持本地收藏夹管理，请使用主界面的收藏 / 取消收藏操作。";
        return false;
    }

    private void ReloadFavoritesForCurrentMode()
    {
        LoadFavorites();
        RefreshFavoriteFolders(GetCurrentDefaultFavoritesFolder());
        RefreshFavoritesView();
        UpdateFavoriteButtonState();
    }

    private void LoadAccountFavoritesCache()
    {
        _hasAccountFavoritesCache = false;
        _favoriteFolders[AccountFavoritesFolder] = [];

        var cachePath = AppPaths.AccountFavoritesCacheFile(_settings.SiteHost, _settings.AccountUserId);
        if (string.IsNullOrWhiteSpace(cachePath) || !File.Exists(cachePath))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(cachePath));
            List<VideoSummary> videos;
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                videos = ParseFavoriteVideos(document.RootElement);
            }
            else
            {
                var imported = ParseFavoriteImport(document.RootElement.GetRawText());
                videos = imported.Values.SelectMany(list => list).ToList();
            }

            _favoriteFolders[AccountFavoritesFolder] = new ObservableCollection<VideoSummary>(videos);
            _hasAccountFavoritesCache = true;
        }
        catch (Exception ex)
        {
            LogError("favorites-account", $"读取账号收藏夹本地缓存失败: {cachePath}", ex);
            _favoriteFolders[AccountFavoritesFolder] = [];
            _hasAccountFavoritesCache = false;
        }
    }

    private bool TrySaveAccountFavoritesCache(string category, string failureMessage)
    {
        if (!IsAccountFavoritesMode)
        {
            return false;
        }

        var cachePath = AppPaths.AccountFavoritesCacheFile(_settings.SiteHost, _settings.AccountUserId);
        if (string.IsNullOrWhiteSpace(cachePath))
        {
            return false;
        }

        try
        {
            var videos = _favoriteFolders.TryGetValue(AccountFavoritesFolder, out var favorites)
                ? favorites
                : Enumerable.Empty<VideoSummary>();
            var records = GetFavoriteRecords(videos);
            AtomicFile.WriteAllText(cachePath, JsonSerializer.Serialize(records, FavoritesJsonOptions));
            _hasAccountFavoritesCache = true;
            return true;
        }
        catch (Exception ex)
        {
            LogError(category, failureMessage, ex);
            return false;
        }
    }

    private async Task SyncAccountFavoritesOnStartupAsync()
    {
        if (_startupAccountFavoritesSyncAttempted || !IsAccountFavoritesMode)
        {
            return;
        }

        _startupAccountFavoritesSyncAttempted = true;
        if (_hasAccountFavoritesCache)
        {
            // 启动时直接复用已保存的账号收藏夹缓存，不再每次打开都全量重新拉取；
            // 仅在首次尚无本地缓存、新增/取消收藏或用户手动刷新时向远端同步。
            if (_favoriteFolders.TryGetValue(AccountFavoritesFolder, out var cached) && cached.Count > 0)
            {
                PrimeThumbnails(cached);
            }
            return;
        }

        await SyncAccountFavoritesAsync(allowVerificationPrompt: false);
    }

    private async Task<HanimeAccountIdentity?> BindAccountInBrowserAsync(bool switchAccount, CancellationToken cancellationToken = default)
    {
        var browser = GetSessionWindow();
        var identity = await RunBrowserAccountLoginAsync(browser, switchAccount, cancellationToken);
        if (identity is null)
        {
            return null;
        }

        await browser.HasValidSessionCookiesAsync(cancellationToken);
        if (!await SyncVerifiedSessionAsync(browser, cancellationToken))
            throw new InvalidOperationException("站点会话已切换，请重新绑定账号。");

        try
        {
            var accountService = GetAccountService();
            var email = await accountService.TryFetchAccountEmailAsync(identity.UserId, cancellationToken);
            if (!string.IsNullOrWhiteSpace(email))
            {
                identity = identity with { Email = email };
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogInfo("favorites-account", $"绑定后读取账号邮箱跳过: {ex.Message}");
        }

        return identity;
    }

    /// <summary>仅在收到明确确认的账号登录失效异常（非 Cloudflare 拦截或网络异常）时弹窗提醒并支持一键重新登录。</summary>
    private async Task HandleAccountSessionExpiredAsync(
        AccountSessionExpiredException ex,
        bool isStartupAutoSync,
        Func<Task>? retryActionAsync = null)
    {
        if (_isWindowClosing || !IsAccountFavoritesMode || _isAccountExpiredPromptOpen)
        {
            return;
        }

        if (isStartupAutoSync && _startupAccountExpiredPrompted)
        {
            return;
        }

        _isAccountExpiredPromptOpen = true;
        if (isStartupAutoSync)
        {
            _startupAccountExpiredPrompted = true;
        }

        try
        {
            StatusText.Text = ex.Message;
            var answer = MessageBox.Show(
                this,
                "当前绑定账号的登录状态已失效，无法同步收藏夹或修改账号收藏。\n\n是否立即打开内置浏览器重新登录？",
                "账号登录已失效",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (answer != MessageBoxResult.Yes || _isWindowClosing || !IsAccountFavoritesMode)
            {
                return;
            }

            StatusText.Text = "正在打开内置浏览器重新登录账号...";
            HanimeAccountIdentity? identity;
            try
            {
                identity = await BindAccountInBrowserAsync(switchAccount: true);
            }
            catch (Exception bindEx)
            {
                if (!_isWindowClosing)
                {
                    LogError("favorites-account", "重新登录账号失败", bindEx);
                    StatusText.Text = $"重新登录账号失败: {bindEx.Message}";
                }
                return;
            }

            if (_isWindowClosing || !IsAccountFavoritesMode)
            {
                return;
            }

            if (identity is null)
            {
                StatusText.Text = "已取消重新登录，你也可以稍后在「设置 → 站点与收藏」中重新登录。";
                return;
            }

            _settings.AccountUserId = identity.UserId;
            _settings.AccountUserName = identity.UserName;
            if (!string.IsNullOrWhiteSpace(identity.Email))
            {
                _settings.AccountEmail = identity.Email;
            }
            SaveSettings();
            _startupAccountExpiredPrompted = false;
            StatusText.Text = $"已重新登录账号 {identity.UserName}，正在同步收藏夹...";
        }
        finally
        {
            _isAccountExpiredPromptOpen = false;
        }

        if (retryActionAsync is not null && !_isWindowClosing && IsAccountFavoritesMode)
        {
            await retryActionAsync();
        }
    }

    private async Task SyncAccountFavoritesAsync(bool allowVerificationPrompt = true)
    {
        if (!IsAccountFavoritesMode || _isWindowClosing)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_settings.AccountUserId) && string.IsNullOrWhiteSpace(_settings.AccountEmail))
        {
            StatusText.Text = "同步账号模式需要在设置中绑定账号。";
            return;
        }

        // 新一次同步取消旧的在途同步，避免换绑/刷新被直接丢弃或由旧响应回写覆盖。
        var syncCts = new CancellationTokenSource();
        var previousCts = Interlocked.Exchange(ref _accountSyncCancellation, syncCts);
        if (previousCts is not null)
        {
            try { previousCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        var syncVersion = Interlocked.Increment(ref _accountSyncVersion);
        var syncSiteHost = _settings.SiteHost;
        var syncUserId = _settings.AccountUserId;
        var syncEmail = _settings.AccountEmail;

        bool IsStillCurrent() =>
            !_isWindowClosing &&
            !syncCts.IsCancellationRequested &&
            syncVersion == Volatile.Read(ref _accountSyncVersion) &&
            IsAccountFavoritesMode &&
            string.Equals(syncSiteHost, _settings.SiteHost, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(syncUserId, _settings.AccountUserId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(syncEmail, _settings.AccountEmail, StringComparison.OrdinalIgnoreCase);

        try
        {
            StatusText.Text = "正在同步账号收藏夹...";
            async Task<(HanimeAccountIdentity Account, IReadOnlyList<VideoSummary> Videos)?> FetchAccountAndFavoritesAsync()
            {
                var browser = GetSessionWindow();
                var accountService = GetAccountService();
                var account = await accountService.EnsureSessionAccountAsync(
                    syncEmail,
                    syncCts.Token,
                    knownUserId: syncUserId,
                    knownUserName: _settings.AccountUserName);
                if (!IsStillCurrent()) return null;

                // 登录响应里的 Set-Cookie 已进入 WebView2；导出后同时更新站点 Cookie 缓存与 HttpClient。
                if (!await SyncVerifiedSessionAsync(browser, syncCts.Token) || !IsStillCurrent()) return null;

                var videos = await accountService.FetchFavoriteVideosAsync(account.UserId, syncCts.Token);
                if (!IsStillCurrent()) return null;
                return (account, videos);
            }

            (HanimeAccountIdentity Account, IReadOnlyList<VideoSummary> Videos)? synced;
            try
            {
                synced = await FetchAccountAndFavoritesAsync();
            }
            catch (Exception ex) when (allowVerificationPrompt && IsCloudflareSessionError(ex) && IsStillCurrent())
            {
                var verified = await EnsureVerifiedSessionAtSiteRootAsync(
                    "同步账号收藏夹遇到 Cloudflare 验证，正在打开验证窗口...",
                    syncCts.Token,
                    ex);
                if (!IsStillCurrent()) return;
                if (!verified)
                {
                    StatusText.Text = "站点验证未完成，账号收藏夹同步已取消。";
                    return;
                }

                synced = await FetchAccountAndFavoritesAsync();
            }

            if (synced is not { } result || !IsStillCurrent()) return;
            var (account, videos) = result;

            _favoriteFolders.Clear();
            if (!string.IsNullOrWhiteSpace(account.Email))
            {
                _settings.AccountEmail = account.Email;
            }
            _settings.AccountUserId = account.UserId;
            _settings.AccountUserName = account.UserName;
            SaveSettings();
            ApplyDownloadedFlags(videos);
            _favoriteFolders[AccountFavoritesFolder] = new ObservableCollection<VideoSummary>(videos);
            TrySaveAccountFavoritesCache("favorites-account", "保存账号收藏夹本地缓存失败");
            RefreshFavoriteFolders(AccountFavoritesFolder);
            RefreshFavoritesView();
            UpdateFavoriteButtonState();
            PrimeThumbnails(videos);

            _startupAccountExpiredPrompted = false;
            StatusText.Text = $"账号收藏夹已同步：{videos.Count} 个视频。";
            LogInfo("favorites-account", $"账号收藏夹同步完成: user={account.UserId}, count={videos.Count}");
        }
        catch (OperationCanceledException) when (syncCts.IsCancellationRequested || _isWindowClosing)
        {
        }
        catch (Exception ex) when (syncCts.IsCancellationRequested || _isWindowClosing)
        {
            LogInfo("favorites-account", $"账号收藏夹同步已取消: {ex.Message}");
        }
        catch (AccountSessionExpiredException ex)
        {
            if (IsStillCurrent())
            {
                LogError("favorites-account", "账号登录状态已失效（收藏夹同步）", ex);
                await HandleAccountSessionExpiredAsync(
                    ex,
                    isStartupAutoSync: !allowVerificationPrompt,
                    retryActionAsync: () => SyncAccountFavoritesAsync(allowVerificationPrompt: true));
            }
        }
        catch (Exception ex)
        {
            if (IsStillCurrent())
            {
                LogError("favorites-account", "账号收藏夹同步失败", ex);
                StatusText.Text = $"账号收藏夹同步失败: {ex.Message}";
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _accountSyncCancellation, null, syncCts);
            syncCts.Dispose();
        }
    }
    private async Task ToggleAccountFavoriteAsync(VideoSummary summary)
    {
        if (IsVideoFavorited(summary.VideoId))
        {
            var result = MessageBox.Show(this, "该视频已在账号收藏中，要取消收藏吗？", "取消账号收藏", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result == MessageBoxResult.Yes)
            {
                await RemoveSelectedAccountFavoritesAsync([summary]);
            }
            return;
        }

        await AddVideosToAccountFavoritesAsync([summary]);
    }

    private async Task AddVideosToAccountFavoritesAsync(IReadOnlyList<VideoSummary> videos)
    {
        await SetAccountFavoriteAsync(videos, shouldBeFavorite: true);
    }

    private async Task RemoveSelectedAccountFavoritesAsync(IReadOnlyList<VideoSummary> videos)
    {
        await SetAccountFavoriteAsync(videos, shouldBeFavorite: false);
    }

    private async Task SetAccountFavoriteAsync(IReadOnlyList<VideoSummary> videos, bool shouldBeFavorite)
    {
        if (_isWindowClosing || !IsAccountFavoritesMode || videos.Count == 0)
        {
            return;
        }

        AccountSessionExpiredException? expiredFailure = null;
        var shouldRefreshAfterMutation = false;
        var expectedSiteHost = string.Empty;
        var expectedUserId = string.Empty;
        await _accountFavoriteGate.WaitAsync();
        try
        {
            if (_isWindowClosing || !IsAccountFavoritesMode || videos.Count == 0)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(_settings.AccountUserId))
            {
                StatusText.Text = "请先到设置中绑定同步账号。";
                return;
            }

            expectedSiteHost = _settings.SiteHost;
            expectedUserId = _settings.AccountUserId;
            bool IsSameAccountContext() =>
                !_isWindowClosing &&
                IsAccountFavoritesMode &&
                string.Equals(expectedSiteHost, _settings.SiteHost, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(expectedUserId, _settings.AccountUserId, StringComparison.OrdinalIgnoreCase);

            var accountService = GetAccountService();
            var targetVideoId = videos.Count == 1
                ? videos[0].VideoId
                : _currentDetails?.VideoId ?? GetSelectedVideoSummary()?.VideoId;
            var changedCount = 0;
            var succeededCount = 0;
            Exception? failure = null;

            foreach (var video in videos)
            {
                if (!IsSameAccountContext())
                {
                    return;
                }

                var wasFolderPresent = _favoriteFolders.TryGetValue(AccountFavoritesFolder, out var favorites);
                if (favorites is null)
                {
                    favorites = [];
                    _favoriteFolders[AccountFavoritesFolder] = favorites;
                    wasFolderPresent = false;
                }

                var existing = favorites.FirstOrDefault(item =>
                    string.Equals(item.VideoId, video.VideoId, StringComparison.OrdinalIgnoreCase));
                var originalIndex = existing is null ? -1 : favorites.IndexOf(existing);
                var localChanged = false;

                // 先更新 UI 状态，避免按钮等待网络响应。
                if (shouldBeFavorite && existing is null)
                {
                    favorites.Insert(0, video);
                    localChanged = true;
                }
                else if (!shouldBeFavorite && existing is not null)
                {
                    favorites.RemoveAt(originalIndex);
                    localChanged = true;
                }

                if (localChanged)
                {
                    changedCount++;
                    RefreshAccountFavoritesImmediate(video.VideoId, !wasFolderPresent);
                }

                try
                {
                    bool success;
                    try
                    {
                        success = await accountService.SetFavoriteAsync(
                            video.VideoId,
                            shouldBeFavorite,
                            expectedUserId);
                    }
                    catch (Exception ex) when (IsCloudflareSessionError(ex) && IsSameAccountContext())
                    {
                        var verified = await EnsureVerifiedSessionAtSiteRootAsync(
                            "账号收藏操作遇到 Cloudflare 验证，正在打开验证窗口...",
                            CancellationToken.None,
                            ex);
                        if (!IsSameAccountContext())
                        {
                            return;
                        }

                        if (!verified)
                        {
                            throw new InvalidOperationException("站点验证未完成，账号收藏未生效。");
                        }

                        accountService = GetAccountService();
                        success = await accountService.SetFavoriteAsync(
                            video.VideoId,
                            shouldBeFavorite,
                            expectedUserId);
                    }

                    if (!IsSameAccountContext())
                    {
                        // 等待接口期间用户切换了模式/站点/账号，不再修改当前收藏夹集合。
                        return;
                    }
                    if (!success)
                    {
                        throw new InvalidOperationException($"收藏接口未确认视频 {video.VideoId} 的操作结果。");
                    }
                    succeededCount++;
                }
                catch (Exception ex)
                {
                    if (localChanged && IsSameAccountContext() &&
                        _favoriteFolders.TryGetValue(AccountFavoritesFolder, out var currentFavorites) &&
                        ReferenceEquals(currentFavorites, favorites))
                    {
                        if (shouldBeFavorite)
                        {
                            var added = favorites.FirstOrDefault(item =>
                                string.Equals(item.VideoId, video.VideoId, StringComparison.OrdinalIgnoreCase));
                            if (added is not null)
                            {
                                favorites.Remove(added);
                            }
                        }
                        else if (existing is not null && originalIndex >= 0)
                        {
                            favorites.Insert(Math.Min(originalIndex, favorites.Count), existing);
                        }

                        RefreshAccountFavoritesImmediate(video.VideoId, refreshFolders: true);
                    }

                    failure = ex;
                    LogError("favorites-account", "调用账号收藏接口失败", ex);
                    break;
                }
            }

            if (!IsSameAccountContext())
            {
                return;
            }

            UpdateFavoriteButtonState(targetVideoId);
            if (succeededCount > 0)
            {
                TrySaveAccountFavoritesCache("favorites-account", "保存账号收藏夹本地缓存失败");
            }

            if (failure is not null)
            {
                StatusText.Text = $"账号收藏操作失败: {failure.Message}";
                expiredFailure = failure as AccountSessionExpiredException;
                return;
            }

            _startupAccountExpiredPrompted = false;
            shouldRefreshAfterMutation = succeededCount > 0;
            StatusText.Text = shouldBeFavorite
                ? $"已通过账号接口收藏 {Math.Max(changedCount, succeededCount)} 个视频，正在刷新收藏夹..."
                : $"已通过账号接口取消收藏 {Math.Max(changedCount, succeededCount)} 个视频，正在刷新收藏夹...";
        }
        finally
        {
            _accountFavoriteGate.Release();
        }

        if (shouldRefreshAfterMutation &&
            !_isWindowClosing &&
            IsAccountFavoritesMode &&
            string.Equals(expectedSiteHost, _settings.SiteHost, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(expectedUserId, _settings.AccountUserId, StringComparison.OrdinalIgnoreCase))
        {
            await SyncAccountFavoritesAsync(allowVerificationPrompt: true);
            return;
        }

        if (expiredFailure is not null)
        {
            await HandleAccountSessionExpiredAsync(
                expiredFailure,
                isStartupAutoSync: false,
                retryActionAsync: async () =>
                {
                    await SyncAccountFavoritesAsync(allowVerificationPrompt: true);
                    await SetAccountFavoriteAsync(videos, shouldBeFavorite);
                });
        }
    }

    private void RefreshAccountFavoritesImmediate(string videoId, bool refreshFolders)
    {
        if (refreshFolders)
        {
            RefreshFavoriteFolders(AccountFavoritesFolder);
            RefreshFavoritesView();
        }
        else
        {
            _favoritesView?.Refresh();
            FavoritesList.Items.Refresh();
        }

        UpdateFavoriteButtonState(videoId);
    }
}
