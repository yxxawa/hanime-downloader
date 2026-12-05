using Hanime1Downloader.CSharp.Models;
using Hanime1Downloader.CSharp.Services;
using Hanime1Downloader.CSharp.Views;
using System.Collections.ObjectModel;
using System.Threading;
using System.Windows;

namespace Hanime1Downloader.CSharp;

public partial class MainWindow
{
    private const string AccountFavoritesFolder = "账号收藏夹";
    private bool _startupAccountFavoritesSyncAttempted;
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

    private async Task SyncAccountFavoritesOnStartupAsync()
    {
        if (_startupAccountFavoritesSyncAttempted || !IsAccountFavoritesMode)
        {
            return;
        }

        _startupAccountFavoritesSyncAttempted = true;
        await SyncAccountFavoritesAsync();
    }

    private async Task<HanimeAccountIdentity> BindAccountAsync(string email, string password)
    {
        var browser = GetSessionWindow();
        var accountService = GetAccountService();
        var identity = await accountService.EnsureLoggedInAsync(email, password);
        if (!await SyncVerifiedSessionAsync(browser, CancellationToken.None))
            throw new InvalidOperationException("站点会话已切换，请重新绑定账号。");
        return identity;
    }

    private async Task SyncAccountFavoritesAsync()
    {
        if (!IsAccountFavoritesMode || _isWindowClosing)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_settings.AccountEmail))
        {
            StatusText.Text = "同步账号模式需要在设置中填写账号邮箱。";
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
        var syncEmail = _settings.AccountEmail;

        bool IsStillCurrent() =>
            !_isWindowClosing &&
            !syncCts.IsCancellationRequested &&
            syncVersion == Volatile.Read(ref _accountSyncVersion) &&
            IsAccountFavoritesMode &&
            string.Equals(syncSiteHost, _settings.SiteHost, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(syncEmail, _settings.AccountEmail, StringComparison.OrdinalIgnoreCase);

        try
        {
            StatusText.Text = "正在同步账号收藏夹...";
            var browser = GetSessionWindow();
            var accountService = GetAccountService();
            var account = await accountService.EnsureLoggedInAsync(
                syncEmail,
                string.Empty,
                syncCts.Token);
            if (!IsStillCurrent()) return;

            // 登录响应里的 Set-Cookie 已进入 WebView2；导出后同时更新站点 Cookie 缓存与 HttpClient。
            if (!await SyncVerifiedSessionAsync(browser, syncCts.Token) || !IsStillCurrent()) return;

            var videos = await accountService.FetchFavoriteVideosAsync(account.UserId, syncCts.Token);
            if (!IsStillCurrent()) return;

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
            RefreshFavoriteFolders(AccountFavoritesFolder);
            RefreshFavoritesView();
            UpdateFavoriteButtonState();
            PrimeThumbnails(videos);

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

            var expectedSiteHost = _settings.SiteHost;
            var expectedUserId = _settings.AccountUserId;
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
                    var success = await accountService.SetFavoriteAsync(
                        video.VideoId,
                        shouldBeFavorite,
                        expectedUserId);
                    if (!IsSameAccountContext())
                    {
                        // 等待接口期间用户切换了模式/站点/账号，不再修改当前收藏夹集合。
                        return;
                    }
                    if (!success)
                    {
                        throw new InvalidOperationException($"收藏接口未确认视频 {video.VideoId} 的操作结果。");
                    }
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
            if (failure is not null)
            {
                StatusText.Text = $"账号收藏操作失败: {failure.Message}";
                return;
            }

            StatusText.Text = shouldBeFavorite
                ? $"已通过账号接口收藏 {changedCount} 个视频。"
                : $"已通过账号接口取消收藏 {changedCount} 个视频。";
        }
        finally
        {
            _accountFavoriteGate.Release();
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
