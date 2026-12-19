using Hanime1Downloader.CSharp.Models;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Hanime1Downloader.CSharp.Services;

/// <summary>
/// 媒体下载服务：MP4（断点续传 + 重试 + 416 兜底 + 瞬时速度）与 HLS/m3u8（变体选择、
/// 分片下载、AES-128 解密、合并）统一入口。所有媒体 URL 强制通过 <see cref="ValidateHttpUrl"/>
/// 的安全校验（HTTP/HTTPS、无凭据、拒绝本机/私有网络地址、拒绝重解析点）。
/// </summary>
public sealed partial class DownloadService
{
    private const int BufferSize = 1024 * 1024;
    private readonly HttpClient _httpClient;
    private readonly Uri _referrer;
    private readonly DownloadRetryPolicy _retryPolicy;
    private readonly TimeSpan _readIdleTimeout;
    private readonly ConcurrentDictionary<Uri, byte[]> _keyCache = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _activeFileWrites = new();
    private int _activeFileWriteSequence;
    /// <summary>HLS 分片并行下载并发数。</summary>
    private const int HlsSegmentConcurrency = 4;

    private IDisposable TrackActiveFileWrite()
    {
        var id = Interlocked.Increment(ref _activeFileWriteSequence);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _activeFileWrites[id] = completion;
        return new ActiveFileWriteScope(this, id, completion);
    }

    /// <summary>退出前短暂等待正在写入的临时文件句柄在后台线程落盘关闭，避免缓冲丢失且不阻塞于 UI 线程。</summary>
    public void WaitForActiveWritesToClose(TimeSpan timeout)
    {
        var tasks = _activeFileWrites.Values.Select(tcs => tcs.Task).ToArray();
        if (tasks.Length == 0)
        {
            return;
        }

        try
        {
            Task.WhenAll(tasks).Wait(timeout);
        }
        catch
        {
            // 退出时尽最大努力等待文件句柄落盘关闭，不阻断进程退出。
        }
    }

    private sealed class ActiveFileWriteScope(DownloadService owner, int id, TaskCompletionSource completion) : IDisposable
    {
        public void Dispose()
        {
            owner._activeFileWrites.TryRemove(id, out _);
            completion.TrySetResult();
        }
    }

    public DownloadService(
        HttpClient httpClient,
        string siteHost = "hanime1.me",
        DownloadRetryPolicy? retryPolicy = null,
        TimeSpan? readIdleTimeout = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        var normalizedHost = (siteHost ?? "hanime1.me").Trim().TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalizedHost))
        {
            normalizedHost = "hanime1.me";
        }

        _referrer = new Uri($"https://{normalizedHost}/");
        _retryPolicy = retryPolicy ?? new DownloadRetryPolicy();
        _readIdleTimeout = readIdleTimeout ?? TimeSpan.FromSeconds(15);
        if (_readIdleTimeout <= TimeSpan.Zero || _readIdleTimeout.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(readIdleTimeout));
        }
    }

    public async Task<DownloadProbeResult> ProbeAsync(string url, CancellationToken cancellationToken = default)
    {
        var uri = ValidateHttpUrl(url);
        if (LooksLikePlaylistUrl(uri))
        {
            var parsedPlaylist = await LoadPlaylistAsync(uri, cancellationToken);
            return new DownloadProbeResult
            {
                ContentType = "application/vnd.apple.mpegurl",
                ContentLength = null,
                IsPartial = false,
                Playlist = parsedPlaylist
            };
        }

        // MP4 的单字节探测只是提示。失败后直接进入正式下载，避免在同一节点先耗尽一轮重试。
        using var request = CreateRequest(new MediaAttempt(uri), 0, 0);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        ValidateHttpUrl(GetEffectiveRequestUri(response, uri).AbsoluteUri);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            return new DownloadProbeResult
            {
                ContentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty,
                ContentLength = response.Content.Headers.ContentRange?.Length,
                IsPartial = false
            };
        }

        response.EnsureSuccessStatusCode();
        EnsureMediaResponse(response);
        var contentLength = response.Content.Headers.ContentRange?.Length
            ?? (response.StatusCode == HttpStatusCode.OK ? response.Content.Headers.ContentLength : null);
        return new DownloadProbeResult
        {
            ContentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty,
            ContentLength = contentLength,
            IsPartial = response.StatusCode == HttpStatusCode.PartialContent
        };
    }

    /// <summary>下载媒体并返回实际成品路径；MPEG-TS HLS 的成品使用 .ts 扩展名。</summary>
    public async Task<string> DownloadAsync(
        string url,
        string outputPath,
        IProgress<DownloadProgressInfo>? progress = null,
        string? mediaType = null,
        CancellationToken cancellationToken = default,
        M3u8Playlist? preloadedPlaylist = null,
        int targetQuality = 0,
        Func<CancellationToken, Task<Uri?>>? resolveAlternateMp4 = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var uri = ValidateHttpUrl(url);
        var finalPath = ValidateOutputPath(outputPath);
        var tmpPath = finalPath + ".tmp";
        RejectReparsePoint(finalPath);
        RejectReparsePoint(tmpPath);
        if (File.Exists(finalPath))
        {
            throw new InvalidOperationException($"目标文件已存在，拒绝覆盖: {finalPath}");
        }

        await using var progressMonitor = new DownloadProgressMonitor(progress, cancellationToken);
        progress = progressMonitor;
        var isPlaylist = LooksLikePlaylistUrl(uri) || IsPlaylistMediaType(mediaType);
        if (isPlaylist)
        {
            return await DownloadHlsAsync(uri, finalPath, progress, cancellationToken, preloadedPlaylist, targetQuality);
        }

        await ExecuteMediaWithRetryAsync(uri,
            async (attempt, token) =>
            {
                await DownloadSingleAttemptAsync(attempt, tmpPath, progress, token);
                return true;
            },
            cancellationToken, progressMonitor, resolveAlternateMp4);

        // 本地重命名放在网络重试之外，避免目标文件冲突等确定性 IO 错误触发整片重下。
        cancellationToken.ThrowIfCancellationRequested();
        RejectReparsePoint(finalPath);
        File.Move(tmpPath, finalPath, overwrite: false);
        TryDelete(GetResumeMetadataPath(tmpPath));
        return finalPath;
    }

    /// <summary>
    /// 瞬时速度：最近 4 秒、最多 32MB 采样，再做时间加权 EMA 平滑。
    /// 旧实现只有 2MB 采样上限（约等于 2 个 1MB 读块），显示值几乎等于
    /// "两块之间的间隔"，网络抖动会直接反映到界面上，看起来来回跳。
    /// HLS 并行下载后会被多线程调用，因此内部加锁。
    /// </summary>
    private sealed class SpeedWindow
    {
        private const int WindowMs = 4000;
        private const long MaxWindowBytes = 32L * 1024 * 1024;
        private const long MinWindowMs = 500;
        private const double SmoothingTauMs = 1200d;

        private readonly Queue<(long Tick, int Bytes)> _samples = new();
        private readonly object _sync = new();
        private double _smoothedBytesPerSecond;
        private long _lastSampleTick;
        private long _totalBytes;

        public void Add(int bytes)
        {
            if (bytes <= 0)
            {
                return;
            }

            lock (_sync)
            {
                var now = Environment.TickCount64;
                _totalBytes += bytes;
                _samples.Enqueue((now, bytes));
                while (_samples.Count > 0 && now - _samples.Peek().Tick > WindowMs)
                {
                    _samples.Dequeue();
                }

                var totalBytes = _samples.Sum(sample => (long)sample.Bytes);
                while (_samples.Count > 0 && totalBytes > MaxWindowBytes)
                {
                    totalBytes -= _samples.Dequeue().Bytes;
                }

                if (_samples.Count < 2)
                {
                    return;
                }

                var windowMs = now - _samples.Peek().Tick;
                if (windowMs < MinWindowMs)
                {
                    return; // 采样时间太短，先不显示瞬时值（UI 回退到平均速度）
                }

                var instant = totalBytes * 1000d / windowMs;
                if (_smoothedBytesPerSecond <= 0 || _lastSampleTick == 0)
                {
                    _smoothedBytesPerSecond = instant;
                }
                else
                {
                    var elapsed = Math.Max(now - _lastSampleTick, 1L);
                    var alpha = 1d - Math.Exp(-elapsed / SmoothingTauMs);
                    _smoothedBytesPerSecond += alpha * (instant - _smoothedBytesPerSecond);
                }

                _lastSampleTick = now;
            }
        }

        public long TotalBytes
        {
            get { lock (_sync) { return _totalBytes; } }
        }

        public double BytesPerSecond
        {
            get
            {
                lock (_sync)
                {
                    return _smoothedBytesPerSecond;
                }
            }
        }
    }
}
