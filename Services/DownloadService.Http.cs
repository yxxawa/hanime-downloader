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

public sealed partial class DownloadService
{

    private readonly record struct MediaAttempt(Uri Uri, int Number = 1, bool UseHttp11 = false);

    private Task<T> ExecuteMediaWithRetryAsync<T>(
        Uri uri, Func<MediaAttempt, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken, DownloadProgressMonitor? progress = null,
        Func<CancellationToken, Task<Uri?>>? resolveAlternateMp4 = null)
    {
        // 每个 MP4、播放列表或分片独立记录兼容状态，不修改并发任务共享的 HttpClient。
        var retryAfterReset = false;
        var useHttp11 = false;
        return _retryPolicy.ExecuteAsync(async (number, token) =>
        {
            if (number > 1)
                progress?.ReportRetry(number, _retryPolicy.MaxAttempts, retryAfterReset);

            if (retryAfterReset)
            {
                retryAfterReset = false;
                var resolver = resolveAlternateMp4;
                resolveAlternateMp4 = null;
                var alternate = resolver is null ? null : await resolver(token);
                token.ThrowIfCancellationRequested();
                var next = alternate is null ? uri : ValidateHttpUrl(alternate.AbsoluteUri);
                // 新节点重新协商。同一节点握手被重置时，只在客户端允许降级时尝试 HTTP/1.1。
                useHttp11 = !useHttp11 && next.Authority == uri.Authority &&
                    _httpClient.DefaultRequestVersion == HttpVersion.Version20 &&
                    _httpClient.DefaultVersionPolicy == HttpVersionPolicy.RequestVersionOrLower;
                uri = next;
            }

            try
            {
                return await operation(new MediaAttempt(uri, number, useHttp11), token);
            }
            catch (HttpRequestException ex) when (DownloadRetryPolicy.IsTlsConnectionReset(ex))
            {
                token.ThrowIfCancellationRequested();
                retryAfterReset = true;
                throw;
            }
        }, cancellationToken);
    }

    private HttpRequestMessage CreateRequest(MediaAttempt attempt, long? rangeFrom = null, long? rangeTo = null)
    {
        // SendAsync 不会将客户端的默认版本和协商策略复制到手动创建的请求。
        var request = new HttpRequestMessage(HttpMethod.Get, attempt.Uri)
        {
            Version = attempt.UseHttp11 ? HttpVersion.Version11 : _httpClient.DefaultRequestVersion,
            VersionPolicy = _httpClient.DefaultVersionPolicy
        };
        request.Headers.Referrer = _referrer;
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        if (rangeFrom.HasValue || rangeTo.HasValue)
        {
            request.Headers.Range = new RangeHeaderValue(rangeFrom, rangeTo);
        }
        return request;
    }

    public static Uri ValidateHttpUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("媒体地址不是有效的绝对 URL。", nameof(url));
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("媒体地址只允许使用 HTTP 或 HTTPS。", nameof(url));
        }

        if (!string.IsNullOrWhiteSpace(uri.UserInfo))
        {
            throw new ArgumentException("媒体地址不允许携带用户凭据。", nameof(url));
        }

        if (IsLocalOrPrivateHost(uri.Host))
        {
            throw new ArgumentException("媒体地址不能指向本机或私有网络地址。", nameof(url));
        }

        return uri;
    }

    private static string ValidateOutputPath(string outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("输出路径不能为空。", nameof(outputPath));
        }

        var fullPath = Path.GetFullPath(outputPath.Trim());
        if (string.Equals(fullPath, Path.GetPathRoot(fullPath), StringComparison.OrdinalIgnoreCase) ||
            Directory.Exists(fullPath))
        {
            throw new ArgumentException("输出路径必须指向文件。", nameof(outputPath));
        }

        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("输出路径缺少父目录。", nameof(outputPath));
        }

        Directory.CreateDirectory(directory);
        return fullPath;
    }

    private static void RejectReparsePoint(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"拒绝写入重解析文件: {path}");
        }
    }

    private static void ValidatePartialResponse(HttpResponseMessage response, long expectedFrom)
    {
        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            return;
        }

        var range = response.Content.Headers.ContentRange;
        if (range is null || !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) ||
            !range.From.HasValue || range.From.Value != expectedFrom ||
            (range.To.HasValue && range.To.Value < range.From.Value))
        {
            throw new InvalidDataException("服务器返回了无效的 Content-Range，已拒绝写入文件。");
        }

        if (range.To.HasValue && response.Content.Headers.ContentLength is long contentLength)
        {
            var expectedLength = checked(range.To.Value - range.From.Value + 1);
            if (expectedLength != contentLength)
            {
                throw new InvalidDataException("Content-Range 与 Content-Length 不一致，已拒绝写入文件。");
            }
        }
    }

    private static void EnsureMediaResponse(HttpResponseMessage response)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null &&
            (mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) ||
             mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase) ||
             mediaType.Equals("text/plain", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("媒体地址返回了网页内容，当前 Cloudflare 会话可能已失效，请重新验证。");
        }
    }

    private static void EnsurePlaylistResponse(HttpResponseMessage response)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null &&
            (mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) ||
             mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("M3U8 地址返回了网页内容，当前 Cloudflare 会话可能已失效，请重新验证。");
        }
    }

    internal static bool IsPlaylistMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return false;
        }

        return mediaType.Contains("m3u8", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Contains("apple.mpeg", StringComparison.OrdinalIgnoreCase);
    }

    private static Uri GetEffectiveRequestUri(HttpResponseMessage response, Uri fallback) =>
        response.RequestMessage?.RequestUri ?? fallback;

    private static bool LooksLikePlaylistUrl(Uri uri)
    {
        return uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
               uri.Query.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
    }

    private static void ReportProgress(
        IProgress<DownloadProgressInfo>? progress,
        SpeedWindow speedWindow,
        long bytesReceived,
        long? totalBytes,
        DateTime startedAt)
    {
        if (progress is null)
        {
            return;
        }

        var elapsedSeconds = Math.Max((DateTime.UtcNow - startedAt).TotalSeconds, 0.001d);
        progress.Report(new DownloadProgressInfo
        {
            BytesReceived = bytesReceived,
            TotalBytes = totalBytes,
            BytesPerSecond = speedWindow.TotalBytes / elapsedSeconds,
            InstantBytesPerSecond = speedWindow.BytesPerSecond
        });
    }

    private static bool IsLocalOrPrivateHost(string host)
    {
        var normalized = host.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(normalized) ||
            normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(normalized, out var address))
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) ||
            address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return bytes[0] == 0 ||
                   bytes[0] == 10 ||
                   bytes[0] == 127 ||
                   (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   (bytes[0] == 169 && bytes[1] == 254);
        }

        return bytes.Length >= 2 &&
               ((bytes[0] & 0xFE) == 0xFC || (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Error("download", $"清理临时媒体文件失败: {path}", ex);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Error("hls", $"清理 HLS 临时目录失败: {path}", ex);
        }
    }
}
