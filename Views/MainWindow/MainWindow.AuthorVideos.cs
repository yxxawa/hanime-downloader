using Hanime1Downloader.CSharp.Models;
using Hanime1Downloader.CSharp.Services;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Hanime1Downloader.CSharp;

public partial class MainWindow
{
    private readonly ObservableCollection<VideoSummary> _authorVideos = [];
    private string _currentAuthorName = string.Empty;
    private string _loadedAuthorName = string.Empty;
    private int _authorVideosPage = 1;
    private int _authorVideosTotalPages = 1;
    private int _authorVideosRequestVersion;
    private bool _isLoadingAuthorVideos;
    private bool _hasAuthorVideosLoaded;
    private bool _keepAuthorPageOnNextDetailsLoad;
    private bool _preserveAuthorPageForCurrentLoad;
    private CancellationTokenSource? _authorVideosCancellation;

    /// <summary>详情切换时清空作者作品子页；真正的网络请求延迟到用户切到“作者作品”才开始。</summary>
    private void ResetAuthorVideosForDetails()
    {
        CancelPendingAuthorVideos();
        _currentAuthorName = string.Empty;
        _loadedAuthorName = string.Empty;
        _hasAuthorVideosLoaded = false;
        _authorVideos.Clear();
        _authorVideosPage = 1;
        _authorVideosTotalPages = 1;
        AuthorNameText.Text = "未知作者";
        AuthorNameButton.IsEnabled = false;
        AuthorHintText.Visibility = Visibility.Collapsed;
        AuthorVideosSummaryText.Text = "切换到本页后读取作者的全部作品";
        AuthorVideosEmptyText.Text = "当前视频没有可用的作者信息。";
        AuthorVideosEmptyText.Visibility = Visibility.Visible;
        UpdateAuthorVideosPagingUi();
    }

    private void ApplyAuthorForDetails(string? authorName)
    {
        CancelPendingAuthorVideos();
        _currentAuthorName = authorName?.Trim() ?? String.Empty;
        _loadedAuthorName = string.Empty;
        _hasAuthorVideosLoaded = false;
        _authorVideos.Clear();
        _authorVideosPage = 1;
        _authorVideosTotalPages = 1;
        var hasAuthor = !String.IsNullOrWhiteSpace(_currentAuthorName);
        AuthorNameText.Text = hasAuthor
            ? SimplifiedChineseConverter.ToSimplified(_currentAuthorName)
            : "未知作者";
        AuthorNameButton.IsEnabled = hasAuthor;
        AuthorHintText.Visibility = hasAuthor ? Visibility.Visible : Visibility.Collapsed;
        AuthorVideosSummaryText.Text = hasAuthor
            ? "切换到本页后读取作者的全部作品"
            : "当前视频没有可用的作者信息";
        AuthorVideosEmptyText.Text = hasAuthor
            ? "切换到“作者作品”即可读取该作者的全部影片。"
            : "当前视频没有可用的作者信息。";
        AuthorVideosEmptyText.Visibility = Visibility.Visible;
        UpdateAuthorVideosPagingUi();
    }

    private void CancelPendingAuthorVideos()
    {
        Interlocked.Increment(ref _authorVideosRequestVersion);
        var cancellation = Interlocked.Exchange(ref _authorVideosCancellation, null);
        if (cancellation is not null)
        {
            try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
        }

        _isLoadingAuthorVideos = false;
    }

    private void UpdateAuthorVideosPagingUi()
    {
        AuthorPageLabel.Text = $"{_authorVideosPage} / {Math.Max(1, _authorVideosTotalPages)}";
        AuthorFirstPageButton.IsEnabled = !_isLoadingAuthorVideos && _authorVideosPage > 1;
        AuthorPreviousPageButton.IsEnabled = !_isLoadingAuthorVideos && _authorVideosPage > 1;
        AuthorNextPageButton.IsEnabled = !_isLoadingAuthorVideos && _authorVideosPage < _authorVideosTotalPages;
        AuthorLastPageButton.IsEnabled = !_isLoadingAuthorVideos && _authorVideosPage < _authorVideosTotalPages;
    }

    private async void AuthorNameButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (String.IsNullOrWhiteSpace(_currentAuthorName))
        {
            return;
        }

        // 已在作者页时再次点击作者名视为刷新；从其他子页点击时切到作者作品并按需加载。
        if (ReferenceEquals(LeftTabControl.SelectedItem, AuthorVideosTab) && _hasAuthorVideosLoaded)
        {
            await LoadAuthorVideosAsync(1);
            return;
        }

        LeftTabControl.SelectedItem = AuthorVideosTab;
        await EnsureAuthorVideosLoadedAsync();
    }

    private async Task EnsureAuthorVideosLoadedAsync()
    {
        if (String.IsNullOrWhiteSpace(_currentAuthorName) ||
            _isLoadingAuthorVideos ||
            (_hasAuthorVideosLoaded && String.Equals(_loadedAuthorName, _currentAuthorName, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        await LoadAuthorVideosAsync(1);
    }

    private async Task LoadAuthorVideosAsync(int page, bool isRetry = false)
    {
        var author = _currentAuthorName;
        if (String.IsNullOrWhiteSpace(author))
        {
            AuthorVideosSummaryText.Text = "当前视频没有可用的作者信息";
            AuthorVideosEmptyText.Text = "当前视频没有可用的作者信息。";
            AuthorVideosEmptyText.Visibility = Visibility.Visible;
            return;
        }

        CancelPendingAuthorVideos();
        var cts = new CancellationTokenSource();
        _authorVideosCancellation = cts;
        var requestVersion = Interlocked.Increment(ref _authorVideosRequestVersion);
        var normalizedPage = Math.Max(1, page);
        _isLoadingAuthorVideos = true;
        _hasAuthorVideosLoaded = false;
        _authorVideos.Clear();
        AuthorVideosEmptyText.Text = "正在读取作者作品…";
        AuthorVideosEmptyText.Visibility = Visibility.Visible;
        AuthorVideosSummaryText.Text = $"正在读取“{SimplifiedChineseConverter.ToSimplified(author)}”的全部作品…";
        AuthorVideosList.IsEnabled = false;
        UpdateAuthorVideosPagingUi();

        try
        {
            if (!await WaitForSessionRestoreAsync(cts.Token) ||
                requestVersion != Volatile.Read(ref _authorVideosRequestVersion))
            {
                return;
            }

            if (_apiClient is null)
            {
                InitSessionWithoutCf();
            }

            var apiClient = _apiClient;
            if (apiClient is null)
            {
                throw new InvalidOperationException("浏览会话尚未初始化。");
            }

            var result = await apiClient.SearchAsync(author, normalizedPage, filters: null, cancellationToken: cts.Token);
            if (_isWindowClosing ||
                cts.IsCancellationRequested ||
                requestVersion != Volatile.Read(ref _authorVideosRequestVersion) ||
                !String.Equals(author, _currentAuthorName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            ApplyAuthorVideosPage(author, result);
            StatusText.Text = _authorVideosTotalPages <= 1
                ? $"已读取作者“{SimplifiedChineseConverter.ToSimplified(author)}”的作品，共 {_authorVideos.Count} 部。"
                : $"已读取作者“{SimplifiedChineseConverter.ToSimplified(author)}”的作品：第 {_authorVideosPage} / {_authorVideosTotalPages} 页，本页 {_authorVideos.Count} 部。";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _isWindowClosing)
        {
        }
        catch (Exception) when (cts.IsCancellationRequested || _isWindowClosing)
        {
        }
        catch (Exception ex) when (IsCloudflareSessionError(ex))
        {
            if (_isWindowClosing || cts.IsCancellationRequested || requestVersion != Volatile.Read(ref _authorVideosRequestVersion))
            {
                return;
            }

            var restored = false;
            try
            {
                restored = await EnsureVerifiedSessionAsync("读取作者作品需要重新验证站点...", cts.Token, ex);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested || _isWindowClosing)
            {
                return;
            }

            if (_isWindowClosing || cts.IsCancellationRequested || requestVersion != Volatile.Read(ref _authorVideosRequestVersion))
            {
                return;
            }

            if (restored && !isRetry)
            {
                _isLoadingAuthorVideos = false;
                await LoadAuthorVideosAsync(normalizedPage, isRetry: true);
                return;
            }

            SetAuthorVideosLoadFailed("作者作品读取失败，请稍后重试。", ex);
        }
        catch (Exception ex)
        {
            if (_isWindowClosing || cts.IsCancellationRequested || requestVersion != Volatile.Read(ref _authorVideosRequestVersion))
            {
                return;
            }

            SetAuthorVideosLoadFailed("作者作品读取失败，请稍后重试。", ex);
        }
        finally
        {
            if (ReferenceEquals(_authorVideosCancellation, cts))
            {
                _authorVideosCancellation = null;
                _isLoadingAuthorVideos = false;
                AuthorVideosList.IsEnabled = true;
                UpdateAuthorVideosPagingUi();
            }

            cts.Dispose();
        }
    }

    private void SetAuthorVideosLoadFailed(string summary, Exception ex)
    {
        _isLoadingAuthorVideos = false;
        AuthorVideosSummaryText.Text = summary;
        AuthorVideosEmptyText.Text = summary + " 可再次点击作者名重试。";
        AuthorVideosEmptyText.Visibility = _authorVideos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = $"读取作者作品失败: {ex.Message}";
        LogError("author", "读取作者作品失败", ex);
        UpdateAuthorVideosPagingUi();
    }

    /// <summary>把已取得的作者检索页应用到界面；分页网络层与 UI 状态分开，便于离线验证。</summary>
    private void ApplyAuthorVideosPage(string author, SearchPageResult result)
    {
        _loadedAuthorName = author;
        _hasAuthorVideosLoaded = true;
        _authorVideosPage = Math.Max(1, result.CurrentPage);
        _authorVideosTotalPages = Math.Max(1, result.TotalPages);
        _authorVideos.Clear();
        foreach (var video in result.Results)
        {
            _authorVideos.Add(video);
        }
        UpdateVideoSelectionUi();

        ApplyDownloadedFlags(_authorVideos);
        PrimeCardThumbnails(_authorVideos);
        AuthorVideosEmptyText.Text = "该作者暂时没有可用作品。";
        AuthorVideosEmptyText.Visibility = _authorVideos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AuthorVideosSummaryText.Text = _authorVideosTotalPages <= 1
            ? $"共 {_authorVideos.Count} 部作品"
            : $"第 {_authorVideosPage} / {_authorVideosTotalPages} 页 · 本页 {_authorVideos.Count} 部";
        UpdateAuthorVideosPagingUi();
    }

    private async void AuthorFirstPageButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_isLoadingAuthorVideos && _authorVideosPage > 1)
        {
            await LoadAuthorVideosAsync(1);
        }
    }

    private async void AuthorPreviousPageButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_isLoadingAuthorVideos && _authorVideosPage > 1)
        {
            await LoadAuthorVideosAsync(_authorVideosPage - 1);
        }
    }

    private async void AuthorNextPageButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_isLoadingAuthorVideos && _authorVideosPage < _authorVideosTotalPages)
        {
            await LoadAuthorVideosAsync(_authorVideosPage + 1);
        }
    }

    private async void AuthorLastPageButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_isLoadingAuthorVideos && _authorVideosPage < _authorVideosTotalPages)
        {
            await LoadAuthorVideosAsync(_authorVideosTotalPages);
        }
    }

    private async void AuthorVideosList_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isDragSelecting || AuthorVideosList.SelectedItem is not VideoSummary summary)
        {
            return;
        }

        try
        {
            ResultsList.SelectedItem = null;
            FavoritesList.SelectedItem = null;
            HistoryList.SelectedItem = null;
            RelatedList.SelectedItem = null;
            // 从作者作品页打开另一部作品时，右栏继续停留在该作者的作品网格，方便连续浏览。
            _keepAuthorPageOnNextDetailsLoad = _hasAuthorVideosLoaded;
            await LoadDetailsAsync(summary);
        }
        catch (Exception ex)
        {
            HandleUiActionError("details", "读取作者作品详情失败", ex);
        }
    }

    private void AuthorVideosList_OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        ShowVideoListContextMenu(AuthorVideosList, e.GetPosition(AuthorVideosList));
    }
}
