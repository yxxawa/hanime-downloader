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

    private DownloadRetryPolicy CreateDownloadRetryPolicy()
    {
        // MaxAttempts 含首次尝试；0 = 不重试 → 最少 1 次尝试。
        return new DownloadRetryPolicy(maxAttempts: Math.Clamp(_settings.MaxRetries + 1, 1, 9));
    }

    private async Task<VideoSource?> FindAlternateMp4Async(string videoId, VideoSource original, CancellationToken token)
    {
        var api = _apiClient;
        if (api is null || original.Quality <= 0) return null;
        var current = new Uri(original.Url);

        VideoSource? SelectAlternate(VideoDetails? details)
        {
            if (details is null) return null;
            foreach (var candidate in details.Sources)
            {
                if (candidate.Quality != original.Quality || DownloadService.IsPlaylistMediaType(candidate.Type)) continue;
                Uri uri;
                try { uri = DownloadService.ValidateHttpUrl(candidate.Url); }
                catch (ArgumentException) { continue; }
                if (uri.Scheme == Uri.UriSchemeHttps && uri.Authority != current.Authority &&
                    uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
            return null;
        }

        try
        {
            // 先复用播放页已有的同画质备用节点。轻量详情直接走下载页，避免命中播放页的详情缓存。
            var watch = await GetOrLoadVideoDetailsAsync(videoId, QueueDetailsOptions, token);
            var alternate = SelectAlternate(watch);
            if (alternate is null)
            {
                var download = await api.GetDetailsAsync(videoId, VideoDetailsLoadOptions.Basic | VideoDetailsLoadOptions.Sources,
                    token, forceRefresh: true);
                alternate = SelectAlternate(download);
            }
            token.ThrowIfCancellationRequested();
            return ReferenceEquals(api, _apiClient) ? alternate : null;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            // 查找备用地址是可选操作，无法获取时继续原地址的协议兼容重试。
            LogInfo("download", $"未能获取备用下载地址（{ex.GetType().Name}），继续尝试原节点。");
            return null;
        }
    }

    private async Task<bool> DownloadSourceAsync(VideoSource source, string? title, CancellationToken cancellationToken = default, DownloadQueueItem? queueItem = null, bool isRetry = false)
    {
        if (_downloadService is null)
        {
            InitSessionWithoutCf();
        }

        // 路径准备不再逃逸异常：失败只影响当前项，不会中止整个队列运行。
        string downloadDirectory;
        string targetPath;
        var videoId = queueItem?.VideoId;
        if (string.IsNullOrWhiteSpace(videoId))
        {
            videoId = _currentDetailsVideoId;
        }

        try
        {
            downloadDirectory = EnsureDownloadDirectory();
            targetPath = queueItem is null
                ? CreateQueueTargetPath(title, source.Type, videoId, source.Quality)
                : CreateQueueTargetPath(queueItem);
            if (queueItem is not null && !string.IsNullOrWhiteSpace(queueItem.TargetPath))
            {
                try
                {
                    targetPath = DownloadPathGuard.EnsureWithinDirectory(downloadDirectory, queueItem.TargetPath);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
                {
                    LogInfo("download", $"队列目标路径不在下载目录内，已重新生成: {queueItem.TargetPath}; {ex.Message}");
                }
            }
            targetPath = ChooseAvailableDownloadPath(targetPath, queueItem);
            if (queueItem is not null)
            {
                // 路径预留独立于可编辑的队列项，移除任务后也保留到在途工作退出。
                _activeDownloadTargets[queueItem] = targetPath;
                if (!string.Equals(queueItem.TargetPath, targetPath, StringComparison.OrdinalIgnoreCase))
                {
                    queueItem.TargetPath = targetPath;
                    await TrySaveDownloadQueueAsync("queue", "保存下载目标路径失败");
                }
            }
        }
        catch (Exception ex)
        {
            LogError("download", "准备下载路径失败", ex);
            StatusText.Text = $"下载失败: {ex.Message}";
            if (queueItem is not null)
            {
                SetQueueItemVisualState(queueItem, DownloadQueueState.Error, "失败", "下载失败");
                _queueRunCurrentProgress = 0;
                UpdateQueueRuntimeSummaryUi();
            }
            return false;
        }

        try
        {
            var downloadService = _downloadService;
            if (downloadService is null)
            {
                StatusText.Text = "下载会话尚未初始化。";
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (queueItem is not null)
            {
                SetQueueItemVisualState(queueItem, DownloadQueueState.Checking, "检查", "检查链接", showProgress: true, isProgressIndeterminate: true, progressValue: queueItem.ProgressValue);
                _queueRunCurrentTitle = queueItem.Title;
                _queueRunCurrentProgress = queueItem.ProgressValue ?? 0;
                UpdateQueueRuntimeSummaryUi();
            }

            // 探测链接（校验可达性 + 获取文件大小）；失败不阻塞下载。
            var mediaType = source.Type;
            M3u8Playlist? preloadedPlaylist = null;
            try
            {
                var probe = await downloadService.ProbeAsync(source.Url, cancellationToken);
                if (DownloadService.IsPlaylistMediaType(probe.ContentType)) mediaType = probe.ContentType;
                preloadedPlaylist = probe.Playlist;
                LogInfo("download", $"链接探测: type={probe.ContentType}, length={probe.ContentLength}, partial={probe.IsPartial}");
            }
            catch (Exception probeEx) when (probeEx is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogInfo("download", $"链接探测失败，继续尝试下载: {probeEx.Message}");
            }

            if (queueItem is not null)
            {
                var initialProgress = queueItem.ProgressValue ?? DownloadService.TryReadResumeProgress(targetPath)?.Percentage ?? 0;
                SetQueueItemVisualState(queueItem, DownloadQueueState.Downloading, "下载", "准备下载", showProgress: true, progressValue: initialProgress);
                _queueRunCurrentProgress = initialProgress;
                UpdateQueueRuntimeSummaryUi();
            }

            StatusText.Text = $"正在下载到: {targetPath}";
            var lastQueueProgressText = string.Empty;
            var progressClosed = false;
            var progress = new Progress<DownloadProgressInfo>(info =>
            {
                if (progressClosed || (queueItem is not null && queueItem.QueueState != DownloadQueueState.Downloading))
                {
                    return;
                }

                var displaySpeed = info.IsWaitingForData ? 0 : (info.InstantBytesPerSecond > 0 ? info.InstantBytesPerSecond : info.BytesPerSecond);
                var speedText = displaySpeed > 0 ? $"{FormatBytes((long)displaySpeed)}/s" : "0 B/s";
                var remainingText = info.EstimatedRemaining is TimeSpan remaining ? $"剩余 {FormatDuration(remaining)}" : string.Empty;

                if (queueItem is not null)
                {
                    var stateText = info.StatusText ?? (info.IsWaitingForData ? "等待数据" : "下载中");
                    var queueStatusText = info.Percentage is double q
                        ? $"{stateText} {q:0.0}% {speedText} {remainingText}".Trim()
                        : $"{stateText} {FormatBytes(info.BytesReceived)} {speedText}".Trim();
                    if (!string.Equals(queueItem.QueueStatusText, queueStatusText, StringComparison.Ordinal) &&
                        !string.Equals(lastQueueProgressText, queueStatusText, StringComparison.Ordinal))
                    {
                        queueItem.QueueStatusText = queueStatusText;
                        lastQueueProgressText = queueStatusText;
                    }

                    queueItem.StageText = "下载";
                    queueItem.ShowProgress = true;
                    queueItem.IsProgressIndeterminate = info.Percentage is null;
                    queueItem.ProgressValue = info.Percentage;
                    _queueRunCurrentProgress = info.Percentage ?? 0;
                    UpdateQueueRuntimeSummaryUiThrottled();
                }

            });

            try
            {
                async Task<Uri?> ResolveAlternateAsync(CancellationToken token)
                {
                    if (string.IsNullOrWhiteSpace(videoId)) return null;
                    var alternate = await FindAlternateMp4Async(videoId, source, token);
                    if (alternate is null) return null;
                    source = alternate;
                    if (queueItem is not null) queueItem.Url = alternate.Url;
                    var uri = new Uri(alternate.Url);
                    LogInfo("download", $"TLS 握手被重置，切换至同画质下载节点 {uri.IdnHost}。");
                    return uri;
                }

                targetPath = await downloadService.DownloadAsync(source.Url, targetPath, progress, mediaType, cancellationToken,
                    preloadedPlaylist, source.Quality, ResolveAlternateAsync);
            }
            finally
            {
                progressClosed = true;
            }
            if (queueItem is not null)
            {
                SetQueueItemVisualState(queueItem, DownloadQueueState.Finalizing, "收尾", "写入历史", showProgress: true, progressValue: 100);
                _queueRunCurrentProgress = 100;
                UpdateQueueRuntimeSummaryUi();
            }
            var historyUrl = !string.IsNullOrWhiteSpace(queueItem?.VideoId)
                ? $"https://{_settings.SiteHost}/watch?v={queueItem.VideoId}"
                : source.Url;
            if (!string.IsNullOrWhiteSpace(queueItem?.VideoId))
            {
                _historyVideoIds.Add(queueItem.VideoId);
            }
            _historyItems.Insert(0, DownloadHistoryItem.Create(DateTime.Now, Path.GetFileName(targetPath), historyUrl, targetPath));
            RefreshDownloadedFlags();
            LogInfo("download", $"下载完成: {targetPath}");
            if (!await TrySaveDownloadHistoryAsync("history", "保存下载历史失败"))
            {
                RefreshHistoryView();
                StatusText.Text = $"下载完成: {targetPath}，但历史保存失败。";
                return true;
            }

            RefreshHistoryView();
            StatusText.Text = $"下载完成: {targetPath}";
            return true;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient 超时等非用户取消的中断：真正的失败，而非"暂停"。
            if (queueItem is not null)
            {
                SetQueueItemVisualState(queueItem, DownloadQueueState.Error, "失败", "下载失败");
                _queueRunCurrentProgress = 0;
                UpdateQueueRuntimeSummaryUi();
            }
            StatusText.Text = "下载失败: 下载超时或连接中断。";
            LogError("download", $"下载超时/中断: {targetPath}", ex);
            return false;
        }
        catch (OperationCanceledException)
        {
            if (queueItem is not null)
            {
                SetQueueItemPausedVisualState(queueItem);
                _queueRunCurrentProgress = queueItem.ProgressValue ?? _queueRunCurrentProgress;
                UpdateQueueRuntimeSummaryUi();
            }
            StatusText.Text = "下载已暂停。";
            LogInfo("download", $"下载已暂停: {targetPath}");
            return false;
        }
        catch (InsufficientDownloadSpaceException ex)
        {
            if (queueItem is not null)
            {
                SetQueueItemVisualState(queueItem, DownloadQueueState.Error, "失败", "磁盘空间不足");
                _queueRunCurrentProgress = 0;
                UpdateQueueRuntimeSummaryUi();
            }
            StatusText.Text = $"下载失败: 磁盘空间不足（可用 {FormatBytes(ex.AvailableBytes)}，剩余下载约 {FormatBytes(ex.RemainingBytes)}，另需 64 MiB 余量）。";
            LogError("download", $"磁盘空间不足: {targetPath}");
            return false;
        }
        catch (HttpRequestException ex) when (DownloadRetryPolicy.IsTlsConnectionReset(ex) && !cancellationToken.IsCancellationRequested)
        {
            var host = ex.Data[HanimeHttpClientFactory.TlsResetHostKey] as string ?? new Uri(source.Url).IdnHost;
            if (queueItem is not null)
            {
                SetQueueItemVisualState(queueItem, DownloadQueueState.Error, "失败", $"TLS 握手被重置 (10054) · {host}");
                _queueRunCurrentProgress = 0;
                UpdateQueueRuntimeSummaryUi();
            }
            StatusText.Text = $"与 {host} 的 TLS 握手被重置 (10054)，请检查该域名的代理分流或更换节点后重试。";
            LogError("download", $"TLS 握手被重置 (10054)，主机={host}", ex);
            return false;
        }
        catch (Exception ex) when (IsCloudflareSessionError(ex) &&
                                   (IsSiteHostUrl(source.Url) || ex is CloudflareChallengeException || ex is not HttpRequestException))
        {
            if (queueItem is not null)
            {
                SetQueueItemVisualState(queueItem, DownloadQueueState.Verifying, "重验", "等待重验", showProgress: true, isProgressIndeterminate: true, progressValue: queueItem.ProgressValue);
                _queueRunCurrentProgress = queueItem.ProgressValue ?? 0;
                UpdateQueueRuntimeSummaryUi();
            }
            var restored = await EnsureVerifiedSessionAsync("下载过程中检测到 Cloudflare 会话失效，正在自动恢复...", cancellationToken, ex, fallbackRequestUrl: source.Url);
            if (!isRetry && restored && queueItem is not null)
            {
                var refreshed = await ResolveQueueItemSourceAsync(queueItem, cancellationToken, forceRefresh: true);
                if (refreshed is not null)
                {
                    return await DownloadSourceAsync(refreshed, queueItem.Title, cancellationToken, queueItem, isRetry: true);
                }
            }
            if (queueItem is not null)
            {
                if (!restored)
                {
                    SetQueueItemPausedVisualState(queueItem, "站点验证未完成");
                    RequestQueuePause();
                }
                else
                {
                    SetQueueItemVisualState(queueItem, DownloadQueueState.Error, "失败", "重新解析视频源失败");
                }
                _queueRunCurrentProgress = queueItem.ProgressValue ?? 0;
                UpdateQueueRuntimeSummaryUi();
            }
            StatusText.Text = !restored ? "站点验证未完成，已暂停下载队列。" : $"下载失败: {ex.Message}";
            LogError("download", $"下载失败: {targetPath}", ex);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Gone } && !IsSiteHostUrl(source.Url))
        {
            // 媒体 CDN（vdownload.hembed.com 等）的 403/410 通常是签名过期，与 Cloudflare 会话无关：
            // 不触发重验，直接强制刷新视频源（绕过 HTML 缓存拿新 token）后按重试策略重试。
            if (!isRetry)
            {
                StatusText.Text = "媒体链接已过期，正在重新解析视频源...";
                LogInfo("download", $"媒体链接过期（{(ex as HttpRequestException)?.StatusCode}），重新解析源: {source.Url}");
                try
                {
                    return await CreateDownloadRetryPolicy().ExecuteAsync(async (_, token) =>
                    {
                        VideoSource? refreshed;
                        try
                        {
                            if (queueItem is not null)
                            {
                                refreshed = await ResolveQueueItemSourceAsync(queueItem, token, forceRefresh: true);
                            }
                            else if (!string.IsNullOrWhiteSpace(videoId))
                            {
                                var details = await GetOrLoadVideoDetailsAsync(videoId, VideoDetailsLoadOptions.Basic | VideoDetailsLoadOptions.Sources, token, forceRefresh: true);
                                refreshed = details?.Sources.OrderByDescending(item => item.Quality).FirstOrDefault();
                            }
                            else
                            {
                                refreshed = null;
                            }
                        }
                        catch (Exception resolveEx) when (IsCloudflareSessionError(resolveEx))
                        {
                            if (queueItem is not null)
                            {
                                SetQueueItemVisualState(queueItem, DownloadQueueState.Verifying, "重验", "等待重验", showProgress: true, isProgressIndeterminate: true, progressValue: queueItem.ProgressValue);
                                UpdateQueueRuntimeSummaryUi();
                            }

                            var restored = await EnsureVerifiedSessionAsync("重新解析视频源时检测到 Cloudflare 验证，正在自动恢复...", token, resolveEx);
                            if (!restored)
                            {
                                if (queueItem is not null)
                                {
                                    SetQueueItemPausedVisualState(queueItem, "站点验证未完成");
                                    RequestQueuePause();
                                    UpdateQueueRuntimeSummaryUi();
                                }
                                return false;
                            }

                            refreshed = queueItem is not null
                                ? await ResolveQueueItemSourceAsync(queueItem, token, forceRefresh: true)
                                : !string.IsNullOrWhiteSpace(videoId)
                                    ? (await GetOrLoadVideoDetailsAsync(videoId, VideoDetailsLoadOptions.Basic | VideoDetailsLoadOptions.Sources, token, forceRefresh: true))
                                        ?.Sources.OrderByDescending(item => item.Quality).FirstOrDefault()
                                    : null;
                        }

                        if (refreshed is null)
                        {
                            // StatusCode 为空 → 触发策略重试。
                            throw new HttpRequestException("重新解析视频源失败，未拿到可用链接。", null, null);
                        }

                        var downloaded = await DownloadSourceAsync(refreshed, queueItem?.Title ?? title, token, queueItem, isRetry: true);
                        if (!downloaded && !token.IsCancellationRequested)
                        {
                            // 非瞬时本地错误（如磁盘空间不足）不再包装成 IOException 重复重试 9 次。
                            if (queueItem is not null && queueItem.QueueStatusText is "磁盘空间不足" or "目标文件已存在")
                            {
                                return false;
                            }

                            throw new IOException("重新解析后的下载仍然失败。");
                        }

                        return downloaded;
                    }, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    if (queueItem is not null)
                    {
                        SetQueueItemPausedVisualState(queueItem);
                        _queueRunCurrentProgress = queueItem.ProgressValue ?? _queueRunCurrentProgress;
                        UpdateQueueRuntimeSummaryUi();
                    }
                    StatusText.Text = "下载已暂停。";
                    return false;
                }
            }
            if (queueItem is not null)
            {
                SetQueueItemVisualState(queueItem, DownloadQueueState.Error, "失败", "媒体链接已过期");
                _queueRunCurrentProgress = 0;
                UpdateQueueRuntimeSummaryUi();
            }
            StatusText.Text = $"下载失败: {ex.Message}";
            LogError("download", $"下载失败: {targetPath}", ex);
            return false;
        }
        catch (Exception ex)
        {
            if (queueItem is not null)
            {
                SetQueueItemVisualState(queueItem, DownloadQueueState.Error, "失败", "下载失败", progressValue: null);
                _queueRunCurrentProgress = 0;
                UpdateQueueRuntimeSummaryUi();
            }
            StatusText.Text = $"下载失败: {ex.Message}";
            LogError("download", $"下载失败: {targetPath}", ex);
            return false;
        }
    }

    private string CreateQueueTargetPath(string? title, string? type, string? videoId, int quality,
        string? namingRule = null, string? author = null, string? uploadDate = null, DateTime? namingTime = null)
    {
        // 先生成逻辑目标路径；HLS 合并时按实际容器决定成品扩展名。
        var relativePath = DownloadNaming.BuildRelativePath(namingRule ?? _settings.FileNamingRule,
            new DownloadNamingContext(title, videoId, quality, author, uploadDate, namingTime));
        return GetDownloadTargetPath(EnsureDownloadDirectory(), relativePath);
    }

    private string CreateQueueTargetPath(DownloadQueueItem item) => CreateQueueTargetPath(
        item.Title, item.Type, item.VideoId, item.Quality, item.NamingRule,
        item.NamingAuthor, item.NamingDate ?? item.UploadDate, item.NamingTime);

    private bool IsDownloadPathReferenced(string path, DownloadQueueItem? except)
    {
        var transportStreamPath = DownloadService.GetTransportStreamOutputPath(path);
        bool SameStem(string? other) => !string.IsNullOrWhiteSpace(other) &&
            string.Equals(DownloadService.GetTransportStreamOutputPath(other), transportStreamPath, StringComparison.OrdinalIgnoreCase);
        return _activeDownloadTargets.Any(pair => !ReferenceEquals(pair.Key, except) && SameStem(pair.Value)) ||
               _downloadQueue.Any(item => !ReferenceEquals(item, except) && SameStem(item.TargetPath));
    }

    private string ReserveUniqueQueueTargetPath(string preferredPath, DownloadQueueItem? except, HashSet<string>? extraReservedStems = null)
    {
        var directory = Path.GetDirectoryName(preferredPath)!;
        var stem = Path.GetFileNameWithoutExtension(preferredPath);
        var extension = Path.GetExtension(preferredPath);
        for (var number = 1; ; number++)
        {
            var suffix = $" ({number})";
            var path = number == 1 ? preferredPath : Path.Combine(directory, stem[..Math.Min(stem.Length, 180 - suffix.Length)] + suffix + extension);
            var stemKey = DownloadService.GetTransportStreamOutputPath(path);
            var alreadyReserved = extraReservedStems?.Contains(stemKey) == true;
            if (!alreadyReserved && !IsDownloadPathReferenced(path, except))
            {
                extraReservedStems?.Add(stemKey);
                return path;
            }
        }
    }

    private string ChooseAvailableDownloadPath(string preferredPath, DownloadQueueItem? queueItem)
    {
        var directory = Path.GetDirectoryName(preferredPath)!;
        var stem = Path.GetFileNameWithoutExtension(preferredPath);
        var extension = Path.GetExtension(preferredPath);
        for (var number = 1; ; number++)
        {
            var suffix = $" ({number})";
            var path = number == 1 ? preferredPath : Path.Combine(directory, stem[..Math.Min(stem.Length, 180 - suffix.Length)] + suffix + extension);
            var transportStreamPath = DownloadService.GetTransportStreamOutputPath(path);
            var mp4Path = Path.ChangeExtension(path, ".mp4");
            var canKeepPartial = number == 1 && string.Equals(path, queueItem?.TargetPath, StringComparison.OrdinalIgnoreCase);
            if (!File.Exists(path) && !Directory.Exists(path) &&
                !File.Exists(transportStreamPath) && !Directory.Exists(transportStreamPath) &&
                !File.Exists(mp4Path) && !Directory.Exists(mp4Path) &&
                !IsDownloadPathReferenced(path, queueItem) &&
                (canKeepPartial || (!File.Exists(path + ".tmp") && !Directory.Exists(path + ".hls"))))
            {
                return path;
            }
        }
    }

    private static string GetDownloadTargetPath(string directory, string fileName)
    {
        var candidatePath = Path.Combine(directory, fileName);
        return DownloadPathGuard.EnsureWithinDirectory(directory, candidatePath);
    }

    private string EnsureDownloadDirectory()
    {
        var directory = string.IsNullOrWhiteSpace(_settings.DownloadPath)
            ? AppPaths.DefaultDownloadDirectory
            : _settings.DownloadPath;
        return DownloadPathGuard.NormalizeDirectory(directory);
    }

    private static string SanitizeFileName(string title)
    {
        return DownloadPathGuard.SanitizeFileName(title, $"hanime_{DateTime.Now:yyyyMMdd_HHmmss}");
    }

    private string BuildQueueCompletionStatusText(string selectionPrefix)
    {
        if (_queueRunFailedCount > 0 && _queueRunCompletedCount > 0)
        {
            return $"{selectionPrefix}下载完成，成功 {_queueRunCompletedCount} 项，失败 {_queueRunFailedCount} 项。";
        }

        if (_queueRunFailedCount > 0)
        {
            return $"{selectionPrefix}下载结束，失败 {_queueRunFailedCount} 项，可使用重新解析失败项继续。";
        }

        return $"{selectionPrefix}下载完成，共完成 {_queueRunCompletedCount} 项。";
    }
}
