using Hanime1Downloader.CSharp.Models;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Hanime1Downloader.CSharp.Services;

public sealed partial class DownloadService
{
    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailable,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

    private sealed record ResumeMetadata(string RequestUrl, string ResponseUrl, string EntityTag, long? TotalBytes);
    private sealed record MediaWriteOutcome(long BytesReceived, long? TotalBytes, ResumeMetadata? ActiveResume);

    public sealed record PersistedDownloadProgress(
        long BytesReceived,
        long? TotalBytes,
        double? Percentage,
        bool IsHls = false,
        int CompletedSegments = 0,
        int TotalSegments = 0);

    internal static string GetResumeMetadataPath(string temporaryPath) => temporaryPath + ".resume.tmp";

    /// <summary>
    /// 归一化用于断点续传身份比对的媒体 URL：忽略易变的查询签名参数（token/expires/secure 等）
    /// 与同域 CDN 边缘节点编号（如 vdownload-3.hembed.com 与 vdownload-8.hembed.com），
    /// 同时保留协议、端口、主域名与精确文件路径；真正的内容一致性仍由强 ETag / If-Range / 总字节数把关。
    /// </summary>
    internal static string NormalizeResumeUrlKey(Uri uri)
    {
        var host = NormalizeEdgeHost(uri.Host);
        var port = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        return $"{uri.Scheme.ToLowerInvariant()}://{host}{port}{uri.AbsolutePath}";
    }

    internal static bool IsSameResumeResource(string? storedUrl, Uri currentUri) =>
        !string.IsNullOrWhiteSpace(storedUrl) &&
        Uri.TryCreate(storedUrl, UriKind.Absolute, out var storedUri) &&
        string.Equals(NormalizeResumeUrlKey(storedUri), NormalizeResumeUrlKey(currentUri), StringComparison.Ordinal);

    private static string NormalizeEdgeHost(string host)
    {
        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        var firstDot = normalized.IndexOf('.');
        if (firstDot <= 0)
        {
            return normalized;
        }

        var rest = normalized[(firstDot + 1)..];
        if (!rest.Contains('.'))
        {
            return normalized;
        }

        var prefix = normalized[..firstDot];
        var end = prefix.Length;
        while (end > 0 && char.IsAsciiDigit(prefix[end - 1]))
        {
            end--;
        }
        if (end < prefix.Length && end > 0 && prefix[end - 1] == '-')
        {
            end--;
        }
        if (end <= 0)
        {
            return normalized;
        }

        return string.Concat(prefix.AsSpan(0, end), ".", rest);
    }

    private static bool IsReparsePointPath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return false;
        }

        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    /// <summary>读取目标路径已落盘的可续传进度（供重启恢复或暂停展示使用）。</summary>
    public static PersistedDownloadProgress? TryReadResumeProgress(string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return null;
        }

        try
        {
            var tmpPath = targetPath + ".tmp";
            var metadataPath = GetResumeMetadataPath(tmpPath);
            if (File.Exists(tmpPath) && File.Exists(metadataPath) &&
                !IsReparsePointPath(tmpPath) && !IsReparsePointPath(metadataPath))
            {
                var existingBytes = new FileInfo(tmpPath).Length;
                if (existingBytes > 0)
                {
                    var metadata = JsonSerializer.Deserialize<ResumeMetadata>(File.ReadAllText(metadataPath));
                    if (metadata is not null &&
                        (metadata.TotalBytes is null || (metadata.TotalBytes > 0 && existingBytes <= metadata.TotalBytes)) &&
                        EntityTagHeaderValue.TryParse(metadata.EntityTag, out var tag) && IsStrongEntityTag(tag))
                    {
                        var percentage = metadata.TotalBytes is long total && total > 0
                            ? Math.Clamp(existingBytes * 100d / total, 0d, 100d)
                            : (double?)null;
                        return new PersistedDownloadProgress(existingBytes, metadata.TotalBytes, percentage);
                    }
                }
            }

            var workDirectory = targetPath + ".hls";
            if (Directory.Exists(workDirectory) && !IsReparsePointPath(workDirectory))
            {
                var hlsMetaPath = Path.Combine(workDirectory, HlsResumeMetadataFileName);
                HlsResumeMetadata? hlsMeta = null;
                if (File.Exists(hlsMetaPath) && !IsReparsePointPath(hlsMetaPath))
                {
                    try
                    {
                        hlsMeta = JsonSerializer.Deserialize<HlsResumeMetadata>(File.ReadAllText(hlsMetaPath));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                    {
                        hlsMeta = null;
                    }
                }

                var searchPattern = hlsMeta is not null && !string.IsNullOrWhiteSpace(hlsMeta.Fingerprint)
                    ? $"segment_{hlsMeta.Fingerprint}_*.bin"
                    : "segment_*.bin";
                var completedSegments = 0;
                var cachedBytes = 0L;
                foreach (var segmentFile in Directory.EnumerateFiles(workDirectory, searchPattern, SearchOption.TopDirectoryOnly))
                {
                    if (IsReparsePointPath(segmentFile))
                    {
                        continue;
                    }

                    var length = new FileInfo(segmentFile).Length;
                    if (length > 0)
                    {
                        completedSegments++;
                        cachedBytes += length;
                    }
                }

                if (cachedBytes > 0)
                {
                    var totalSegments = hlsMeta is not null && hlsMeta.TotalSegments > 0 ? hlsMeta.TotalSegments : 0;
                    double? percentage = totalSegments > 0
                        ? Math.Clamp(completedSegments * 100d / totalSegments, 0d, 100d)
                        : null;
                    return new PersistedDownloadProgress(cachedBytes, null, percentage, IsHls: true, completedSegments, totalSegments);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            AppLogger.Info("download", $"读取本地续传进度失败，忽略: {ex.Message}");
        }

        return null;
    }

    private async Task DownloadSingleAttemptAsync(
        Uri uri,
        string tmpPath,
        IProgress<DownloadProgressInfo>? progress,
        int attempt,
        CancellationToken cancellationToken)
    {
        var metadataPath = GetResumeMetadataPath(tmpPath);
        RejectReparsePoint(tmpPath);
        RejectReparsePoint(metadataPath);
        var existingBytes = File.Exists(tmpPath) ? new FileInfo(tmpPath).Length : 0L;
        var resume = existingBytes > 0 ? TryReadResumeMetadata(metadataPath, uri, existingBytes) : null;
        var speedWindow = new SpeedWindow();
        var startedAt = DateTime.UtcNow;

        AppLogger.Info("download", $"[attempt {attempt}] 下载: {uri} resume={resume is not null} existing={existingBytes}");
        if (attempt == 1)
        {
            ReportProgress(progress, speedWindow, resume is null ? 0 : existingBytes, resume?.TotalBytes, startedAt);
        }

        MediaWriteOutcome outcome;
        using (var request = CreateRequest(HttpMethod.Get, uri, resume is null ? null : existingBytes, null))
        {
            if (resume is not null)
            {
                request.Headers.IfRange = new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(resume.EntityTag));
            }
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            ValidateHttpUrl(GetEffectiveRequestUri(response, uri).AbsoluteUri);

            if (resume is not null &&
                (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable ||
                 (response.StatusCode == HttpStatusCode.PartialContent && !CanAppend(response, uri, resume, existingBytes))))
            {
                // 416 的长度不是内容身份；同长的不同版本也可能得到 416。校验不过时发起完整请求。
                AppLogger.Info("download", $"断点未通过校验，重新下载: {uri}");
                response.Dispose();
                TryDelete(metadataPath);
                using var restart = CreateRequest(HttpMethod.Get, uri, null, null);
                using var restarted = await _httpClient.SendAsync(restart, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                ValidateHttpUrl(GetEffectiveRequestUri(restarted, uri).AbsoluteUri);
                outcome = await WriteMediaResponseAsync(restarted, uri, tmpPath, metadataPath, 0, null, speedWindow, startedAt, progress, cancellationToken);
            }
            else
            {
                var appendAt = resume is not null && response.StatusCode == HttpStatusCode.PartialContent ? existingBytes : 0;
                var activeResume = appendAt > 0 ? resume : null;
                outcome = await WriteMediaResponseAsync(response, uri, tmpPath, metadataPath, appendAt, activeResume, speedWindow, startedAt, progress, cancellationToken);
            }
        }

        // 支持服务端按分段上限返回 206 Partial Content（RFC 9110）：顺次继续拉取后续区间而不计入失败重试。
        while (outcome.TotalBytes is long expectedTotal && outcome.BytesReceived < expectedTotal)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var chunkRequest = CreateRequest(HttpMethod.Get, uri, outcome.BytesReceived, null);
            if (outcome.ActiveResume is { } activeResume)
            {
                chunkRequest.Headers.IfRange = new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(activeResume.EntityTag));
            }

            using var chunkResponse = await _httpClient.SendAsync(chunkRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            ValidateHttpUrl(GetEffectiveRequestUri(chunkResponse, uri).AbsoluteUri);
            if (chunkResponse.StatusCode != HttpStatusCode.PartialContent ||
                (outcome.ActiveResume is not null && !CanAppend(chunkResponse, uri, outcome.ActiveResume, outcome.BytesReceived)))
            {
                throw new IOException("分段续传期间媒体资源发生变化或服务端未返回 206，需重新下载。");
            }

            var nextOutcome = await WriteMediaResponseAsync(
                chunkResponse,
                uri,
                tmpPath,
                metadataPath,
                outcome.BytesReceived,
                outcome.ActiveResume,
                speedWindow,
                startedAt,
                progress,
                cancellationToken);
            if (nextOutcome.BytesReceived <= outcome.BytesReceived)
            {
                throw new IOException("分段续传未收到新数据，终止当前尝试。");
            }

            outcome = nextOutcome;
        }
    }

    private static ResumeMetadata? TryReadResumeMetadata(string path, Uri uri, long existingBytes)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var metadata = JsonSerializer.Deserialize<ResumeMetadata>(File.ReadAllText(path));
            return metadata is not null &&
                   IsSameResumeResource(metadata.RequestUrl, uri) &&
                   (metadata.TotalBytes is null || existingBytes <= metadata.TotalBytes) &&
                   EntityTagHeaderValue.TryParse(metadata.EntityTag, out var tag) && IsStrongEntityTag(tag)
                ? metadata
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLogger.Info("download", $"读取续传校验信息失败，将重新下载: {ex.Message}");
            return null;
        }
    }

    private static bool IsStrongEntityTag(EntityTagHeaderValue? tag) => tag is { IsWeak: false } && tag.Tag != "*";

    private static bool CanAppend(HttpResponseMessage response, Uri uri, ResumeMetadata resume, long existingBytes)
    {
        var tag = response.Headers.ETag;
        var range = response.Content.Headers.ContentRange;
        if (!IsStrongEntityTag(tag) || tag!.Tag != resume.EntityTag ||
            !IsSameResumeResource(resume.ResponseUrl, GetEffectiveRequestUri(response, uri)) ||
            range?.To is not long end || range.Length is not long total || end >= total ||
            (resume.TotalBytes is long previousTotal && previousTotal != total))
        {
            return false;
        }

        try
        {
            ValidatePartialResponse(response, existingBytes);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private async Task<MediaWriteOutcome> WriteMediaResponseAsync(
        HttpResponseMessage response,
        Uri uri,
        string tmpPath,
        string metadataPath,
        long appendAt,
        ResumeMetadata? currentResume,
        SpeedWindow speedWindow,
        DateTime startedAt,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        response.EnsureSuccessStatusCode();
        EnsureMediaResponse(response);
        long? totalBytes;
        long? responseEnd;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            ValidatePartialResponse(response, appendAt);
            var range = response.Content.Headers.ContentRange!;
            if (range.To is not long end || range.Length is not long total || end >= total)
            {
                throw new InvalidDataException("部分响应没有有效的文件总长度，无法确认下载完整性。");
            }
            totalBytes = total;
            responseEnd = end + 1;
        }
        else if (response.StatusCode == HttpStatusCode.OK)
        {
            responseEnd = totalBytes = response.Content.Headers.ContentLength;
        }
        else
        {
            throw new InvalidDataException($"媒体服务器返回了意外的状态码 {(int)response.StatusCode}。");
        }

        var tag = response.Headers.ETag;
        var metadata = appendAt == 0 && IsStrongEntityTag(tag)
            ? new ResumeMetadata(uri.AbsoluteUri, GetEffectiveRequestUri(response, uri).AbsoluteUri, tag!.Tag, totalBytes)
            : null;
        var finalBytes = await ReadMediaStreamAsync(response, tmpPath, metadataPath, metadata, appendAt, speedWindow, startedAt,
            progress, cancellationToken, totalBytes, responseEnd);
        return new MediaWriteOutcome(finalBytes, totalBytes, metadata ?? currentResume);
    }

    private async Task<long> ReadMediaStreamAsync(
        HttpResponseMessage response,
        string tmpPath,
        string metadataPath,
        ResumeMetadata? metadata,
        long bytesReceived,
        SpeedWindow speedWindow,
        DateTime startedAt,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken cancellationToken,
        long? totalBytes,
        long? responseEnd)
    {
        var append = bytesReceived > 0;
        var keepPartialFile = append;
        var lastReportedBytes = bytesReceived;
        var lastReportedAt = Environment.TickCount64;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var _input = input.ConfigureAwait(false);
            if (!append)
            {
                // 先移除旧标识，截断数据后再保存新标识，避免旧字节被当作新资源的断点。
                TryDelete(metadataPath);
            }
            using var writeScope = TrackActiveFileWrite();
            var output = new FileStream(tmpPath, append ? FileMode.Append : FileMode.Create,
                FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            try
            {
                if (append && output.Length != bytesReceived)
                {
                    throw new IOException("临时文件长度在续传前发生变化，已拒绝追加数据。");
                }
                CheckRemainingDownloadSpace(tmpPath, totalBytes, bytesReceived);
                if (metadata is not null)
                {
                    await AtomicFile.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(metadata)).ConfigureAwait(false);
                }

                var buffer = new byte[BufferSize];
                int bytesRead;
                while ((bytesRead = await ReadWithIdleTimeoutAsync(input, buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (responseEnd is long limit && bytesRead > limit - bytesReceived)
                    {
                        throw new InvalidDataException("响应正文超出服务器声明的媒体范围，已拒绝写入。");
                    }
                    await output.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                    bytesReceived += bytesRead;
                    keepPartialFile = true;
                    speedWindow.Add(bytesRead);

                    var now = Environment.TickCount64;
                    if (bytesReceived == totalBytes || bytesReceived - lastReportedBytes >= 512 * 1024 || now - lastReportedAt >= 150)
                    {
                        ReportProgress(progress, speedWindow, bytesReceived, totalBytes, startedAt);
                        lastReportedBytes = bytesReceived;
                        lastReportedAt = now;
                    }
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                var expectedEnd = response.StatusCode == HttpStatusCode.PartialContent && responseEnd is long chunkEnd
                    ? chunkEnd
                    : totalBytes;
                if (expectedEnd is long expectedLength && bytesReceived != expectedLength)
                {
                    throw new IOException($"下载流提前结束：收到 {bytesReceived} 字节，预期 {expectedLength} 字节。");
                }
                if (bytesReceived == 0)
                {
                    throw new IOException("媒体服务器没有返回可保存的数据。");
                }
                ReportProgress(progress, speedWindow, bytesReceived, totalBytes, startedAt);
                return bytesReceived;
            }
            finally
            {
                await output.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            if (!keepPartialFile && File.Exists(tmpPath) && new FileInfo(tmpPath).Length == 0)
            {
                TryDelete(tmpPath);
                TryDelete(metadataPath);
            }
            throw;
        }
    }

    private static void CheckRemainingDownloadSpace(string tmpPath, long? totalBytes, long bytesReceived)
    {
        if (totalBytes is not long total || total <= bytesReceived) return;
        long available;
        try
        {
            var targetDirectory = Path.GetDirectoryName(tmpPath);
            if (!string.IsNullOrWhiteSpace(targetDirectory) &&
                GetDiskFreeSpaceEx(targetDirectory, out var freeBytesAvailable, out _, out _))
            {
                available = freeBytesAvailable > long.MaxValue ? long.MaxValue : (long)freeBytesAvailable;
            }
            else
            {
                var drive = new DriveInfo(Path.GetPathRoot(tmpPath)!);
                if (!drive.IsReady) return;
                available = drive.AvailableFreeSpace;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLogger.Info("download", $"磁盘空间预检跳过: {ex.Message}");
            return;
        }

        const long margin = 64L * 1024 * 1024;
        var remaining = total - bytesReceived;
        if (available - margin < remaining)
        {
            throw new InsufficientDownloadSpaceException(available, remaining);
        }
    }
}

internal sealed class InsufficientDownloadSpaceException(long availableBytes, long remainingBytes)
    : InvalidOperationException("磁盘空间不足。")
{
    public long AvailableBytes { get; } = availableBytes;
    public long RemainingBytes { get; } = remainingBytes;
}
