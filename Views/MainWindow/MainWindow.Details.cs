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

public partial class MainWindow
{
    private CancellationTokenSource? _durationProbeCts;

    private async void TitleText_OnMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        try
        {
            var title = TitleText.Text;
            if (string.IsNullOrWhiteSpace(title) || title == "请选择左侧视频查看详情。") return;
            var pos = e.GetPosition(TitleText);
            if (!await ClipboardHelper.TrySetTextAsync(title) || _isWindowClosing) return;
            Canvas.SetLeft(TitleCopiedHint, pos.X);
            TitleCopiedHint.Visibility = Visibility.Visible;
            _titleCopiedHintCts?.Cancel();
            _titleCopiedHintCts?.Dispose();
            var cts = new CancellationTokenSource();
            _titleCopiedHintCts = cts;
            try { await Task.Delay(1500, cts.Token); } catch (OperationCanceledException) { return; }
            if (_isWindowClosing || !ReferenceEquals(_titleCopiedHintCts, cts)) return;
            TitleCopiedHint.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            LogError("details", "复制标题失败", ex);
        }
    }

    private async Task LoadDetailsAsync(VideoSummary summary, bool isRetry = false)
    {
        if (_isSearching)
        {
            _keepAuthorPageOnNextDetailsLoad = false;
            return;
        }

        if (string.Equals(_currentDetailsVideoId, summary.VideoId, StringComparison.OrdinalIgnoreCase))
        {
            _keepAuthorPageOnNextDetailsLoad = false;
            return;
        }

        _preserveAuthorPageForCurrentLoad = _keepAuthorPageOnNextDetailsLoad;
        _keepAuthorPageOnNextDetailsLoad = false;
        CancelPendingDetailsLoad();
        var cancellationTokenSource = new CancellationTokenSource();
        _detailsLoadCancellationTokenSource = cancellationTokenSource;
        var requestVersion = Interlocked.Increment(ref _detailsRequestVersion);
        var requestedVideoId = summary.VideoId;
        _isLoadingDetails = true;
        SourcesList.ItemsSource = null;
        SourcesSummaryText.Text = "正在读取详情与视频源...";
        StatusText.Text = $"正在读取 {requestedVideoId} 的详情...";
        ResetDetailsView("正在加载视频信息...");

        try
        {
            LogInfo("details", $"开始读取详情: {requestedVideoId}");
            var details = await GetOrLoadVideoDetailsAsync(requestedVideoId, cancellationToken: cancellationTokenSource.Token);
            if (cancellationTokenSource.IsCancellationRequested ||
                requestVersion != Volatile.Read(ref _detailsRequestVersion) ||
                !string.Equals((GetSelectedVideoSummary()?.VideoId) ?? requestedVideoId, requestedVideoId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (details is null)
            {
                SourcesSummaryText.Text = "详情读取失败，未拿到视频源信息。";
                StatusText.Text = "读取详情失败。";
                return;
            }

            if (string.IsNullOrWhiteSpace(details.Duration) && !string.IsNullOrWhiteSpace(summary.Duration))
            {
                details.Duration = summary.Duration;
            }

            ApplyVideoDetails(details);
            if (string.IsNullOrWhiteSpace(details.Duration) &&
                details.Sources.Count > 0 &&
                _settings.VideoDetailsVisibility.Duration)
            {
                _ = ProbeDurationForCurrentDetailsAsync(details);
            }
            if (!string.IsNullOrWhiteSpace(details.CoverUrl) || !string.IsNullOrWhiteSpace(details.Duration))
            {
                var matched = _favoriteFolders.Values.SelectMany(f => f)
                    .FirstOrDefault(s => string.Equals(s.VideoId, details.VideoId, StringComparison.OrdinalIgnoreCase));
                if (matched is not null)
                {
                    var updated = false;
                    if (!string.IsNullOrWhiteSpace(details.CoverUrl) && string.IsNullOrWhiteSpace(matched.CoverUrl))
                    {
                        matched.CoverUrl = details.CoverUrl;
                        _ = PrimeThumbnailAsync(matched);
                        updated = true;
                    }
                    if (!string.IsNullOrWhiteSpace(details.Duration) && string.IsNullOrWhiteSpace(matched.Duration))
                    {
                        matched.Duration = details.Duration;
                        updated = true;
                    }
                    if (updated && IsAccountFavoritesMode)
                    {
                        TrySaveAccountFavoritesCache("favorites-account", "更新账号收藏夹缓存失败");
                    }
                }
            }
            StatusText.Text = $"已读取 {details.VideoId} 的详情。";
            LogInfo("details", $"详情读取完成: {details.VideoId}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception) when (cancellationTokenSource.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (IsCloudflareSessionError(ex))
        {
            if (_isWindowClosing ||
                requestVersion != Volatile.Read(ref _detailsRequestVersion) ||
                !string.Equals((GetSelectedVideoSummary()?.VideoId) ?? requestedVideoId, requestedVideoId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            SourcesSummaryText.Text = "正在等待站点验证…";
            bool restored;
            try
            {
                restored = await EnsureVerifiedSessionAsync("读取详情需要站点验证，正在打开验证窗口…", cancellationTokenSource.Token, ex);
            }
            catch (OperationCanceledException) when (cancellationTokenSource.IsCancellationRequested || _isWindowClosing)
            {
                return;
            }

            if (_isWindowClosing ||
                cancellationTokenSource.IsCancellationRequested ||
                requestVersion != Volatile.Read(ref _detailsRequestVersion))
            {
                return;
            }

            if (restored && !isRetry)
            {
                SourcesSummaryText.Text = "会话已恢复，正在重新读取详情与视频源...";
                await LoadDetailsAsync(summary, isRetry: true);
                return;
            }

            ResetDetailsView("详情加载失败，请重新选择视频。");
            SourcesSummaryText.Text = "详情加载失败，视频源未读取完成。";
            StatusText.Text = $"读取详情失败: {ex.Message}";
        }
        catch (Exception ex)
        {
            if (_isWindowClosing ||
                requestVersion != Volatile.Read(ref _detailsRequestVersion) ||
                !string.Equals((GetSelectedVideoSummary()?.VideoId) ?? requestedVideoId, requestedVideoId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            ResetDetailsView("详情加载失败，请重新选择视频。");
            SourcesSummaryText.Text = "详情加载失败，视频源未读取完成。";
            StatusText.Text = $"读取详情失败: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_detailsLoadCancellationTokenSource, cancellationTokenSource))
            {
                _detailsLoadCancellationTokenSource = null;
                _isLoadingDetails = false;
            }

            cancellationTokenSource.Dispose();
        }
    }

    private VideoSummary? GetSelectedVideoSummary()
    {
        return ResultsList.SelectedItem as VideoSummary
            ?? FavoritesList.SelectedItem as VideoSummary
            ?? RelatedList.SelectedItem as VideoSummary
            ?? AuthorVideosList.SelectedItem as VideoSummary;
    }

    private void CancelPendingDetailsLoad()
    {
        Interlocked.Increment(ref _detailsRequestVersion);
        _detailsLoadCancellationTokenSource?.Cancel();
        _detailsLoadCancellationTokenSource = null;
        _durationProbeCts?.Cancel();
        _durationProbeCts?.Dispose();
        _durationProbeCts = null;
        _isLoadingDetails = false;
    }

    /// <summary>当详情页 HTML 与卡片均未提供时长时，后台通过轻量媒体头（HLS 清单或 MP4 moov/mvhd）补全时长。</summary>
    private async Task ProbeDurationForCurrentDetailsAsync(VideoDetails details)
    {
        var httpClient = _httpClient;
        if (_isWindowClosing || httpClient is null || details.Sources.Count == 0)
        {
            return;
        }

        _durationProbeCts?.Cancel();
        _durationProbeCts?.Dispose();
        var cts = new CancellationTokenSource();
        _durationProbeCts = cts;
        var videoId = details.VideoId;
        var sources = details.Sources.ToList();
        var referer = details.Url;

        try
        {
            var probed = await VideoDurationProber.ProbeDurationAsync(httpClient, sources, referer, cts.Token);
            if (string.IsNullOrWhiteSpace(probed) || _isWindowClosing || cts.IsCancellationRequested)
            {
                return;
            }

            details.Duration = probed;
            var matchedFavorite = _favoriteFolders.Values.SelectMany(f => f)
                .FirstOrDefault(s => string.Equals(s.VideoId, videoId, StringComparison.OrdinalIgnoreCase));
            if (matchedFavorite is not null && string.IsNullOrWhiteSpace(matchedFavorite.Duration))
            {
                matchedFavorite.Duration = probed;
                if (IsAccountFavoritesMode)
                {
                    TrySaveAccountFavoritesCache("favorites-account", "更新账号收藏夹时长缓存失败");
                }
            }
            if (string.Equals(_currentDetailsVideoId, videoId, StringComparison.OrdinalIgnoreCase))
            {
                DurationText.Text = SimplifiedChineseConverter.ToSimplified(probed);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogInfo("details", $"探测视频时长跳过 ({videoId}): {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_durationProbeCts, cts))
            {
                _durationProbeCts = null;
            }
            cts.Dispose();
        }
    }

    private void ResetDetailsView(string titleText = "请选择左侧视频查看详情。")
    {
        StopInlinePlayback(showCover: true);
        _currentDetails = null;
        _currentDetailsVideoId = null;
        if (!_preserveAuthorPageForCurrentLoad)
        {
            ResetAuthorVideosForDetails();
        }
        ResetHeroCover(titleText.Contains("正在", StringComparison.Ordinal) ? "正在读取视频封面…" : "选择左侧视频后在此预览");
        UpdateCurrentDetailsDownloadedBadge();
        TitleText.Text = titleText;
        UploadDateText.Text = "-";
        LikesText.Text = "-";
        ViewsText.Text = "-";
        DurationText.Text = "-";
        TagsItems.ItemsSource = null;
        TagsItems.Visibility = Visibility.Collapsed;
        TagsEmptyText.Visibility = Visibility.Visible;
        UrlText.Text = string.Empty;
        RelatedList.ItemsSource = null;
        UpdateVideoSelectionUi();
        RelatedEmptyText.Visibility = Visibility.Visible;
        RelatedEmptyText.Text = "选择视频后显示相关推荐";
        SourcesSummaryText.Text = "未加载视频源";
        SourcesList.ItemsSource = null;
        SourcesList.SelectedItem = null;
        ViewDescriptionButton.IsEnabled = false;
        PreviewCoverButton.IsEnabled = false;
        CopyUrlButton.IsEnabled = false;
        OpenVideoPageButton.IsEnabled = false;
        UpdateFavoriteButtonState();
    }

    private void ApplyVideoDetails(VideoDetails details)
    {
        _currentDetails = details;
        _currentDetailsVideoId = details.VideoId;
        TitleText.Text = SimplifiedChineseConverter.ToSimplified(details.Title);
        var authorName = !string.IsNullOrWhiteSpace(details.AuthorQueryName)
            ? details.AuthorQueryName.Trim()
            : !string.IsNullOrWhiteSpace(details.AuthorName)
                ? details.AuthorName.Trim()
                : DownloadNaming.InferAuthor(details.Title);
        details.AuthorQueryName = authorName;
        details.AuthorName = SimplifiedChineseConverter.ToSimplified(authorName);
        var keepAuthorPage = _preserveAuthorPageForCurrentLoad &&
                             _hasAuthorVideosLoaded &&
                             String.Equals(_loadedAuthorName, authorName, StringComparison.OrdinalIgnoreCase);
        if (!keepAuthorPage)
        {
            ApplyAuthorForDetails(authorName);
        }
        UploadDateText.Text = string.IsNullOrWhiteSpace(details.UploadDate) ? "-" : SimplifiedChineseConverter.ToSimplified(details.UploadDate);
        LikesText.Text = string.IsNullOrWhiteSpace(details.Likes) ? "-" : SimplifiedChineseConverter.ToSimplified(details.Likes);
        ViewsText.Text = string.IsNullOrWhiteSpace(details.Views) ? "-" : SimplifiedChineseConverter.ToSimplified(details.Views);
        DurationText.Text = string.IsNullOrWhiteSpace(details.Duration) ? "-" : SimplifiedChineseConverter.ToSimplified(details.Duration);
        var tagLinks = details.Tags
            .Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Select(tag => new TagLink(SimplifiedChineseConverter.ToSimplified(tag), tag))
            .ToList();
        TagsItems.ItemsSource = tagLinks;
        TagsItems.Visibility = tagLinks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TagsEmptyText.Visibility = tagLinks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UrlText.Text = details.Url;
        RelatedList.ItemsSource = details.RelatedVideos;
        UpdateVideoSelectionUi();
        ApplyDownloadedFlags(details.RelatedVideos);
        RelatedEmptyText.Text = "暂无相关视频";
        RelatedEmptyText.Visibility = details.RelatedVideos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCurrentDetailsDownloadedBadge();
        PrimeCardThumbnails(details.RelatedVideos);
        _ = LoadHeroCoverAsync(details);
        SourcesSummaryText.Text = BuildSourcesSummaryText(details);
        SourcesList.ItemsSource = details.Sources;
        SourcesList.SelectedItem = details.Sources.FirstOrDefault();
        HeroPlayButton.IsEnabled = details.Sources.Count > 0;
        ViewDescriptionButton.IsEnabled = !string.IsNullOrWhiteSpace(details.Description);
        PreviewCoverButton.IsEnabled = !string.IsNullOrWhiteSpace(details.CoverUrl);
        CopyUrlButton.IsEnabled = !string.IsNullOrWhiteSpace(details.Url);
        OpenVideoPageButton.IsEnabled = !string.IsNullOrWhiteSpace(details.Url);
        UpdateFavoriteButtonState(details.VideoId);
        ApplyVideoDetailsVisibility();
        _preserveAuthorPageForCurrentLoad = false;
    }

    private async Task ShowVideoDetailsDialogAsync(VideoSummary summary)
    {
        var details = await GetOrLoadVideoDetailsAsync(summary.VideoId, GetActiveVideoDetailsLoadOptions());
        if (details is null)
        {
            StatusText.Text = "读取详情失败。";
            return;
        }

        if (string.IsNullOrWhiteSpace(details.Duration) && !string.IsNullOrWhiteSpace(summary.Duration))
        {
            details.Duration = summary.Duration;
        }

        if (string.IsNullOrWhiteSpace(details.Duration) &&
            details.Sources.Count > 0 &&
            _settings.VideoDetailsVisibility.Duration &&
            _httpClient is not null)
        {
            using var probeCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var probed = await VideoDurationProber.ProbeDurationAsync(_httpClient, details.Sources, details.Url, probeCts.Token);
            if (!string.IsNullOrWhiteSpace(probed))
            {
                details.Duration = probed;
                if (string.Equals(_currentDetailsVideoId, details.VideoId, StringComparison.OrdinalIgnoreCase))
                {
                    DurationText.Text = SimplifiedChineseConverter.ToSimplified(probed);
                }
            }
        }

        var titleText = SimplifiedChineseConverter.ToSimplified(details.Title);
        var uploadDateText = string.IsNullOrWhiteSpace(details.UploadDate) ? "-" : SimplifiedChineseConverter.ToSimplified(details.UploadDate);
        var likesText = string.IsNullOrWhiteSpace(details.Likes) ? "-" : SimplifiedChineseConverter.ToSimplified(details.Likes);
        var viewsText = string.IsNullOrWhiteSpace(details.Views) ? "-" : SimplifiedChineseConverter.ToSimplified(details.Views);
        var durationText = string.IsNullOrWhiteSpace(details.Duration) ? "-" : SimplifiedChineseConverter.ToSimplified(details.Duration);
        var tagsText = details.Tags.Count == 0 ? "-" : string.Join(" / ", details.Tags.Select(SimplifiedChineseConverter.ToSimplified));

        var window = new Window
        {
            Owner = this,
            Title = $"视频信息 - {titleText}",
            Width = 680,
            Height = 440,
            MinWidth = 520,
            MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = AppThemeService.GetBrush("ThemeDialogBackgroundBrush")
        };

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.PreviewMouseLeftButtonDown += (_, e) => TryStartDialogDrag(window, e);

        var headerBorder = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(0, 0, 0, 12),
            Cursor = Cursors.SizeAll
        };

        var header = new DockPanel { LastChildFill = false };
        header.Children.Add(new TextBlock
        {
            Text = "视频详情",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = AppThemeService.GetBrush("ThemeTextPrimaryBrush")
        });
        DockPanel.SetDock(header.Children[^1], Dock.Left);

        var coverButton = new Button
        {
            MinWidth = 84,
            Height = 32,
            Content = "查看封面",
            IsEnabled = !string.IsNullOrWhiteSpace(details.CoverUrl),
            Visibility = _settings.VideoDetailsVisibility.Cover ? Visibility.Visible : Visibility.Collapsed
        };
        coverButton.Click += async (_, _) =>
        {
            try
            {
                await ShowCoverPreviewAsync(details);
            }
            catch (Exception ex)
            {
                HandleUiActionError("cover", "查看封面失败", ex);
            }
        };
        DockPanel.SetDock(coverButton, Dock.Right);
        header.Children.Add(coverButton);
        headerBorder.Child = header;
        root.Children.Add(headerBorder);

        var infoBorder = new Border
        {
            Padding = new Thickness(16, 14, 16, 14),
            Background = AppThemeService.GetBrush("ThemeSurfaceBrush"),
            BorderBrush = AppThemeService.GetBrush("ThemeBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10)
        };
        Grid.SetRow(infoBorder, 1);

        var scrollViewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var visibility = _settings.VideoDetailsVisibility;
        var visibleRows = new List<(string Label, string Value)>();
        if (visibility.Title)
        {
            visibleRows.Add(("标题", titleText));
        }
        if (visibility.UploadDate)
        {
            visibleRows.Add(("上传时间", uploadDateText));
        }
        if (visibility.Likes)
        {
            visibleRows.Add(("点赞", likesText));
        }
        if (visibility.Views)
        {
            visibleRows.Add(("观看", viewsText));
        }
        if (visibility.Duration)
        {
            visibleRows.Add(("时长", durationText));
        }
        if (visibility.Tags)
        {
            visibleRows.Add(("标签", tagsText));
        }
        if (visibleRows.Count == 0)
        {
            visibleRows.Add(("提示", "当前设置未启用详情字段"));
        }

        var infoGrid = new Grid();
        infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < visibleRows.Count; i++)
        {
            infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            AddDetailRow(infoGrid, i, visibleRows[i].Label, visibleRows[i].Value);
        }
        scrollViewer.Content = infoGrid;
        infoBorder.Child = scrollViewer;
        root.Children.Add(infoBorder);

        CustomWindowChrome.WrapWithSlimTitleBar(window, root, window.Title, darkChrome: false, showMinMax: false);
        window.ShowDialog();
        StatusText.Text = $"已查看 {details.VideoId} 的详情。";
    }

    private static void TryStartDialogDrag(Window window, MouseButtonEventArgs e)
    {
        if (e.ClickCount > 1 || e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        for (DependencyObject? current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is Button || current is ScrollBar)
            {
                return;
            }
        }

        window.DragMove();
        e.Handled = true;
    }

    private static void AddDetailRow(Grid grid, int row, string label, string value, bool wrap = true)
    {
        var labelText = new TextBlock
        {
            Text = label,
            Margin = new Thickness(0, 4, 12, 4),
            Foreground = AppThemeService.GetBrush("ThemeTextMutedBrush"),
            FontWeight = FontWeights.Medium,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Top
        };
        Grid.SetRow(labelText, row);
        grid.Children.Add(labelText);

        var valueText = new TextBlock
        {
            Text = value,
            Margin = new Thickness(0, 4, 0, 4),
            Foreground = AppThemeService.GetBrush("ThemeTextBrush"),
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Top,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis
        };
        Grid.SetRow(valueText, row);
        Grid.SetColumn(valueText, 1);
        grid.Children.Add(valueText);
    }

    private void ApplyVideoDetailsVisibility()
    {
        TitleText.Visibility = _settings.VideoDetailsVisibility.Title ? Visibility.Visible : Visibility.Collapsed;
        UploadDateLabel.Visibility = _settings.VideoDetailsVisibility.UploadDate ? Visibility.Visible : Visibility.Collapsed;
        UploadDateText.Visibility = _settings.VideoDetailsVisibility.UploadDate ? Visibility.Visible : Visibility.Collapsed;
        LikesLabel.Visibility = _settings.VideoDetailsVisibility.Likes ? Visibility.Visible : Visibility.Collapsed;
        LikesText.Visibility = _settings.VideoDetailsVisibility.Likes ? Visibility.Visible : Visibility.Collapsed;
        ViewsLabel.Visibility = _settings.VideoDetailsVisibility.Views ? Visibility.Visible : Visibility.Collapsed;
        ViewsText.Visibility = _settings.VideoDetailsVisibility.Views ? Visibility.Visible : Visibility.Collapsed;
        DurationLabel.Visibility = _settings.VideoDetailsVisibility.Duration ? Visibility.Visible : Visibility.Collapsed;
        DurationText.Visibility = _settings.VideoDetailsVisibility.Duration ? Visibility.Visible : Visibility.Collapsed;
        TagsSection.Visibility = _settings.VideoDetailsVisibility.Tags ? Visibility.Visible : Visibility.Collapsed;
        PreviewCoverButton.Visibility = _settings.VideoDetailsVisibility.Cover ? Visibility.Visible : Visibility.Collapsed;
        var showRelated = _settings.VideoDetailsVisibility.RelatedVideos;
        RelatedVideosTab.Visibility = showRelated ? Visibility.Visible : Visibility.Collapsed;
        if (!showRelated && ReferenceEquals(LeftTabControl.SelectedItem, RelatedVideosTab))
        {
            LeftTabControl.SelectedItem = ResultsTab;
        }
    }

    private string BuildSourcesSummaryText(VideoDetails details)
    {
        var basicLoaded = details.LoadOptions.HasFlag(VideoDetailsLoadOptions.Basic);
        var sourcesLoaded = details.LoadOptions.HasFlag(VideoDetailsLoadOptions.Sources);

        if (!basicLoaded)
        {
            return "正在读取详情...";
        }

        if (!sourcesLoaded)
        {
            return "详情已加载，未请求视频源。";
        }

        if (details.Sources.Count == 0)
        {
            return "详情已加载，但当前没有解析到可用视频源。";
        }

        var sourceTypes = details.Sources
            .Select(source => source.TypeText)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToList();
        var typeSuffix = sourceTypes.Count == 0 ? string.Empty : $"，类型 {string.Join("/", sourceTypes)}";
        return $"详情已加载，共 {details.Sources.Count} 个视频源{typeSuffix}";
    }

    private async void PreviewCoverButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_currentDetails is null)
        {
            StatusText.Text = "当前详情没有可用封面。";
            return;
        }

        try
        {
            await ShowCoverPreviewAsync(_currentDetails);
        }
        catch (Exception ex)
        {
            HandleUiActionError("cover", "查看封面失败", ex);
        }
    }

    private async Task ShowCoverPreviewAsync(VideoDetails details)
    {
        if (string.IsNullOrWhiteSpace(details.CoverUrl) || !Uri.TryCreate(details.CoverUrl, UriKind.Absolute, out _))
        {
            StatusText.Text = "当前详情没有可用封面。";
            return;
        }

        StatusText.Text = "正在加载封面...";
        var bitmap = await ThumbnailCacheService.GetAsync(details.CoverUrl, 1280);
        if (_isWindowClosing)
        {
            return;
        }
        if (bitmap is null)
        {
            StatusText.Text = "封面加载失败。";
            return;
        }

        var image = new System.Windows.Controls.Image
        {
            Source = bitmap,
            Stretch = Stretch.Uniform,
            MaxWidth = 640,
            MaxHeight = 480
        };
        var previewBorder = new System.Windows.Controls.Border
        {
            Background = Brushes.Black,
            Padding = new Thickness(12),
            Child = image
        };
        var window = new Window
        {
            Owner = this,
            ShowInTaskbar = false,
            Title = SimplifiedChineseConverter.ToSimplified(details.Title),
            Width = 720,
            Height = 560,
            MinWidth = 520,
            MinHeight = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brushes.Black
        };
        CustomWindowChrome.WrapWithSlimTitleBar(window, previewBorder, window.Title, darkChrome: true, showMinMax: true);
        window.ShowDialog();
        StatusText.Text = "已打开封面预览。";
    }

    private void ViewDescriptionButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_currentDetails is null)
        {
            MessageBox.Show(this, "请先选择一个视频。", "暂无内容", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var description = string.IsNullOrWhiteSpace(_currentDetails.Description)
            ? "暂无简介。"
            : SimplifiedChineseConverter.ToSimplified(_currentDetails.Description);
        var descBorder = new System.Windows.Controls.Border
        {
            Margin = new Thickness(18),
            Padding = new Thickness(18, 16, 18, 16),
            Background = AppThemeService.GetBrush("ThemeSurfaceBrush"),
            BorderBrush = AppThemeService.GetBrush("ThemeBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = description,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13.5,
                    Foreground = AppThemeService.GetBrush("ThemeTextBrush"),
                    LineHeight = 25
                }
            }
        };
        var window = new Window
        {
            Owner = this,
            Title = $"简介 - {SimplifiedChineseConverter.ToSimplified(_currentDetails.Title)}",
            Width = 740,
            Height = 500,
            MinWidth = 520,
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = AppThemeService.GetBrush("ThemeDialogBackgroundBrush")
        };
        CustomWindowChrome.WrapWithSlimTitleBar(window, descBorder, window.Title, darkChrome: false, showMinMax: false);
        window.ShowDialog();
    }

    private async void CopyVideoUrlButton_OnClick(object sender, RoutedEventArgs e)
    {
        var url = UrlText.Text;
        if (string.IsNullOrWhiteSpace(url))
        {
            StatusText.Text = "当前详情没有可复制的链接。";
            return;
        }

        if (!await ClipboardHelper.TrySetTextAsync(url))
        {
            return;
        }

        StatusText.Text = "已复制视频链接。";
    }

    private void OpenVideoPageButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(UrlText.Text))
        {
            StatusText.Text = "当前详情没有可打开的链接。";
            return;
        }

        if (!UpdateChecker.IsSafeHttpUrl(UrlText.Text))
        {
            StatusText.Text = "当前视频页面链接无效。";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = UrlText.Text,
                UseShellExecute = true
            });
            StatusText.Text = "已打开视频页面。";
        }
        catch (Exception ex)
        {
            HandleUiActionError("details", "打开视频页面失败", ex);
        }
    }

    private VideoDetailsLoadOptions GetActiveVideoDetailsLoadOptions()
    {
        // 即使用户隐藏元数据字段，详情标题仍从 watch 页读取，而不是使用下载页的简略标题。
        return VideoDetailsLoadPolicy.ForVisibility(_settings.VideoDetailsVisibility) | VideoDetailsLoadOptions.Meta;
    }

    private async Task<VideoDetails?> GetOrLoadVideoDetailsAsync(string videoId, VideoDetailsLoadOptions? requestedLoadOptions = null, CancellationToken cancellationToken = default, bool forceRefresh = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(videoId) || !await WaitForSessionRestoreAsync(cancellationToken))
        {
            return null;
        }
        if (_apiClient is null) InitSessionWithoutCf();

        var loadOptions = requestedLoadOptions ?? GetActiveVideoDetailsLoadOptions();
        var siteHost = SiteSessionContext.NormalizeHost(_settings.SiteHost);
        var videoPrefix = $"{siteHost}:{videoId}:";
        var cacheKey = $"{videoPrefix}{(int)loadOptions}";
        var legacyPrefix = $"{videoId}:";
        var legacyCacheKey = $"{legacyPrefix}{(int)loadOptions}";

        if (forceRefresh)
        {
            foreach (var key in _videoDetailsCache.Keys.Where(key =>
                         key.StartsWith(videoPrefix, StringComparison.OrdinalIgnoreCase) ||
                         key.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _videoDetailsCache.Remove(key);
            }

            foreach (var key in _videoDetailsInFlight.Keys.Where(key =>
                         key.StartsWith(videoPrefix, StringComparison.OrdinalIgnoreCase) ||
                         key.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _videoDetailsInFlight.Remove(key);
            }
        }

        if (_videoDetailsCache.TryGetValue(cacheKey, out var cached) ||
            _videoDetailsCache.TryGetValue(legacyCacheKey, out cached))
        {
            LogInfoThrottled("details", $"[details-cache] 命中详情缓存: {cacheKey}", TimeSpan.FromSeconds(3));
            return cached;
        }

        var cachedSuperset = _videoDetailsCache
            .Where(pair => pair.Key.StartsWith(videoPrefix, StringComparison.OrdinalIgnoreCase) ||
                           pair.Key.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value)
            .FirstOrDefault(details => (details.LoadOptions & loadOptions) == loadOptions);
        if (cachedSuperset is not null)
        {
            LogInfoThrottled("details", $"[details-cache-superset] 复用详情缓存: {videoId} / {loadOptions}", TimeSpan.FromSeconds(3));
            return cachedSuperset;
        }

        if (_videoDetailsInFlight.TryGetValue(cacheKey, out var existingTask))
        {
            LogInfoThrottled("details", $"[details-inflight] 复用详情任务: {cacheKey}", TimeSpan.FromSeconds(3));
            try { return await existingTask.WaitAsync(cancellationToken); }
            catch (Exception) when (existingTask.IsFaulted || existingTask.IsCanceled)
            {
                if (_videoDetailsInFlight.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, existingTask))
                {
                    _videoDetailsInFlight.Remove(cacheKey);
                }
            }
        }

        var apiClient = _apiClient;
        if (apiClient is null)
        {
            return null;
        }

        // Use CancellationToken.None so the shared task is not tied to any single caller's token
        var detailsTask = apiClient.GetDetailsAsync(videoId, loadOptions, CancellationToken.None, forceRefresh);
        _ = detailsTask.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        _videoDetailsInFlight[cacheKey] = detailsTask;
        try
        {
            var details = await detailsTask.WaitAsync(cancellationToken);
            if (details is not null &&
                ReferenceEquals(_apiClient, apiClient) &&
                string.Equals(SiteSessionContext.NormalizeHost(_settings.SiteHost), siteHost, StringComparison.OrdinalIgnoreCase))
            {
                StoreVideoDetailsCache(cacheKey, details);
            }
            return details;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 调用方提前取消时，安排在后台任务结束后清理 _videoDetailsInFlight，防止过期任务常驻。
            _ = detailsTask.ContinueWith(
                _ => Dispatcher.BeginInvoke(() =>
                {
                    if (_videoDetailsInFlight.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, detailsTask))
                    {
                        _videoDetailsInFlight.Remove(cacheKey);
                    }
                }),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
        catch
        {
            if (_videoDetailsInFlight.TryGetValue(cacheKey, out var inFlight) && ReferenceEquals(inFlight, detailsTask))
            {
                _videoDetailsInFlight.Remove(cacheKey);
            }
            throw;
        }
        finally
        {
            if (_videoDetailsInFlight.TryGetValue(cacheKey, out var inFlight) && ReferenceEquals(inFlight, detailsTask) && detailsTask.IsCompleted)
            {
                _videoDetailsInFlight.Remove(cacheKey);
            }
        }
    }

    /// <summary>详情缓存按插入顺序限制条数，避免长时间浏览导致内存持续增长。</summary>
    private void StoreVideoDetailsCache(string cacheKey, VideoDetails details)
    {
        if (_videoDetailsCache.ContainsKey(cacheKey))
        {
            _videoDetailsCache[cacheKey] = details;
            return;
        }

        _videoDetailsCache[cacheKey] = details;
        _videoDetailsCacheOrder.Enqueue(cacheKey);
        while (_videoDetailsCacheOrder.Count > VideoDetailsCacheMaxEntries &&
               _videoDetailsCacheOrder.TryDequeue(out var oldestKey))
        {
            if (!string.Equals(oldestKey, cacheKey, StringComparison.OrdinalIgnoreCase))
            {
                _videoDetailsCache.Remove(oldestKey);
            }
        }
    }

    private void SavePlayerSettingsSafely()
    {
        try
        {
            SaveSettings();
        }
        catch (Exception ex)
        {
            LogError("player", "保存播放器窗口设置失败", ex);
        }
    }

    private async Task PlayVideoSummaryAsync(VideoSummary summary)
    {
        try
        {
            if (!string.Equals(_currentDetailsVideoId, summary.VideoId, StringComparison.OrdinalIgnoreCase))
            {
                await LoadDetailsAsync(summary);
            }

            if (_isWindowClosing)
            {
                return;
            }

            if (_currentDetails is null ||
                !string.Equals(_currentDetails.VideoId, summary.VideoId, StringComparison.OrdinalIgnoreCase))
            {
                StatusText.Text = "读取详情失败。";
                return;
            }

            await PlayCurrentDetailsInlineAsync();
        }
        catch (Exception ex)
        {
            if (!_isWindowClosing)
            {
                StatusText.Text = $"播放失败: {ex.Message}";
            }
        }
    }

    private async void PlaySourceInline_OnClick(object sender, RoutedEventArgs e)
    {
        if (_isLoadingDetails || sender is not FrameworkElement { Tag: VideoSource source })
        {
            return;
        }

        try
        {
            var title = _currentDetails?.Title ?? GetSelectedVideoSummary()?.Title ?? source.QualityText;
            var videoId = _currentDetailsVideoId;
            await PlayInlineSourceAsync(source, title, videoId);
        }
        catch (Exception ex)
        {
            if (!_isWindowClosing)
            {
                StatusText.Text = $"播放失败: {ex.Message}";
            }
        }
    }

    private void SourcesList_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
    }

    private void SourcesList_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_isLoadingDetails || SourcesList.SelectedItem is not VideoSource source)
        {
            return;
        }

        QueueVideoSource(source);
    }
}
