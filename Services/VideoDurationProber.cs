using Hanime1Downloader.CSharp.Models;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Hanime1Downloader.CSharp.Services;

/// <summary>视频时长归一化与轻量媒体头探测（HLS #EXTINF / MP4 moov-mvhd Range 请求）。</summary>
public static partial class VideoDurationProber
{
    private const int InitialProbeBytes = 64 * 1024;
    private const int FollowUpProbeBytes = 128 * 1024;
    private const int MaxPlaylistChars = 512 * 1024;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);

    [GeneratedRegex(@"^(?:(\d{1,2}):)?(\d{1,2}):(\d{2})$")]
    private static partial Regex ColonDurationRegex();

    [GeneratedRegex(@"^PT(?:(\d+(?:\.\d+)?)H)?(?:(\d+(?:\.\d+)?)M)?(?:(\d+(?:\.\d+)?)S)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Iso8601DurationRegex();

    [GeneratedRegex(@"^(?:(\d+)\s*(?:小时|小時|时|時))?\s*(?:(\d+)\s*(?:分钟|分鐘|分))?\s*(?:(\d+)\s*(?:秒))?$")]
    private static partial Regex ChineseDurationRegex();

    [GeneratedRegex(@"^\d+(?:\.\d+)?$")]
    private static partial Regex PureSecondsRegex();

    /// <summary>将秒数格式化为 mm:ss 或 h:mm:ss（例如 225 -> "03:45"，3725 -> "1:02:05"）。</summary>
    public static string FormatSeconds(double totalSeconds)
    {
        if (!double.IsFinite(totalSeconds) || totalSeconds <= 0)
        {
            return string.Empty;
        }

        var rounded = (long)Math.Round(totalSeconds, MidpointRounding.AwayFromZero);
        if (rounded <= 0)
        {
            return string.Empty;
        }

        var hours = rounded / 3600;
        var minutes = (rounded % 3600) / 60;
        var seconds = rounded % 60;
        return hours > 0
            ? $"{hours}:{minutes:D2}:{seconds:D2}"
            : $"{minutes:D2}:{seconds:D2}";
    }

    /// <summary>归一化常见时长文本（mm:ss / hh:mm:ss / ISO-8601 PT... / 纯秒数 / 中文时长）；无效文本返回空串。</summary>
    public static string NormalizeDurationText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var text = raw.Trim();
        var colon = ColonDurationRegex().Match(text);
        if (colon.Success)
        {
            var hours = colon.Groups[1].Success ? int.Parse(colon.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            var minutes = int.Parse(colon.Groups[2].Value, CultureInfo.InvariantCulture);
            var seconds = int.Parse(colon.Groups[3].Value, CultureInfo.InvariantCulture);
            if (seconds < 60 && (hours == 0 || minutes < 60))
            {
                return FormatSeconds(hours * 3600L + minutes * 60L + seconds);
            }
            return string.Empty;
        }

        var iso = Iso8601DurationRegex().Match(text);
        if (iso.Success && (iso.Groups[1].Success || iso.Groups[2].Success || iso.Groups[3].Success))
        {
            var hours = iso.Groups[1].Success ? double.Parse(iso.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            var minutes = iso.Groups[2].Success ? double.Parse(iso.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            var seconds = iso.Groups[3].Success ? double.Parse(iso.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
            return FormatSeconds(hours * 3600 + minutes * 60 + seconds);
        }

        if (PureSecondsRegex().IsMatch(text) &&
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var numericSeconds) &&
            numericSeconds > 0 && numericSeconds <= 86400)
        {
            return FormatSeconds(numericSeconds);
        }

        var zh = ChineseDurationRegex().Match(text);
        if (zh.Success && (zh.Groups[1].Success || zh.Groups[2].Success || zh.Groups[3].Success))
        {
            var hours = zh.Groups[1].Success ? long.Parse(zh.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            var minutes = zh.Groups[2].Success ? long.Parse(zh.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            var seconds = zh.Groups[3].Success ? long.Parse(zh.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
            return FormatSeconds(hours * 3600 + minutes * 60 + seconds);
        }

        return string.Empty;
    }

    /// <summary>当 HTML 未携带视频时长时，通过轻量请求读取 HLS 清单或 MP4 moov/mvhd 盒获取准确时长。</summary>
    public static async Task<string> ProbeDurationAsync(
        HttpClient httpClient,
        IReadOnlyList<VideoSource> sources,
        string? refererUrl,
        CancellationToken cancellationToken)
    {
        if (httpClient is null || sources is null || sources.Count == 0)
        {
            return string.Empty;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ProbeTimeout);
        var token = timeoutCts.Token;

        // 优先尝试 HLS .m3u8（文本体积小，一次请求即可精确求和 #EXTINF）。
        var hlsSource = sources.FirstOrDefault(IsHlsSource);
        if (hlsSource is not null)
        {
            var hlsDuration = await TryProbeHlsAsync(httpClient, hlsSource.Url, refererUrl, token);
            if (!string.IsNullOrWhiteSpace(hlsDuration))
            {
                return hlsDuration;
            }
        }

        // 回退尝试 MP4 源（优先选择较低清晰度以减少首包开销，仅请求 64KB Range 头）。
        var mp4Candidates = sources
            .Where(source => !IsHlsSource(source) && !string.IsNullOrWhiteSpace(source.Url))
            .OrderBy(source => source.Quality > 0 ? source.Quality : int.MaxValue)
            .Take(2);
        foreach (var mp4Source in mp4Candidates)
        {
            var mp4Duration = await TryProbeMp4Async(httpClient, mp4Source.Url, refererUrl, token);
            if (!string.IsNullOrWhiteSpace(mp4Duration))
            {
                return mp4Duration;
            }
        }

        return string.Empty;
    }

    private static bool IsHlsSource(VideoSource source)
    {
        return (!string.IsNullOrWhiteSpace(source.Type) &&
                source.Type.Contains("mpegurl", StringComparison.OrdinalIgnoreCase)) ||
               (!string.IsNullOrWhiteSpace(source.Url) &&
                source.Url.Split('?')[0].EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<string> TryProbeHlsAsync(
        HttpClient httpClient,
        string url,
        string? refererUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return string.Empty;
            }

            var content = await FetchSmallTextAsync(httpClient, uri, refererUrl, cancellationToken);
            if (string.IsNullOrWhiteSpace(content))
            {
                return string.Empty;
            }

            var playlist = M3u8PlaylistParser.Parse(content, uri);
            if (playlist.Segments.Count == 0 && playlist.Variants.Count > 0)
            {
                var variantUri = playlist.Variants[0].Uri;
                var variantContent = await FetchSmallTextAsync(httpClient, variantUri, refererUrl, cancellationToken);
                if (string.IsNullOrWhiteSpace(variantContent))
                {
                    return string.Empty;
                }

                playlist = M3u8PlaylistParser.Parse(variantContent, variantUri);
            }

            if (playlist.Segments.Count == 0)
            {
                return string.Empty;
            }

            var totalSeconds = playlist.Segments.Sum(segment => segment.Duration > 0 ? segment.Duration : 0);
            return FormatSeconds(totalSeconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task<string> FetchSmallTextAsync(
        HttpClient httpClient,
        Uri uri,
        string? refererUrl,
        CancellationToken cancellationToken)
    {
        using var request = CreateProbeRequest(uri, refererUrl, rangeStart: null, rangeEnd: null);
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return string.Empty;
        }

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is > MaxPlaylistChars)
        {
            return string.Empty;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var buffer = new char[4096];
        var builder = new System.Text.StringBuilder();
        while (builder.Length < MaxPlaylistChars)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, MaxPlaylistChars - builder.Length)), cancellationToken);
            if (read <= 0)
            {
                break;
            }
            builder.Append(buffer, 0, read);
        }

        return builder.ToString();
    }

    private static async Task<string> TryProbeMp4Async(
        HttpClient httpClient,
        string url,
        string? refererUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return string.Empty;
            }

            var (headBytes, totalLength) = await FetchRangeAsync(httpClient, uri, refererUrl, 0, InitialProbeBytes - 1, cancellationToken);
            if (headBytes.Length < 16)
            {
                return string.Empty;
            }

            if (TryParseMp4DurationFromBytes(headBytes, out var seconds, out var nextBoxOffset))
            {
                return FormatSeconds(seconds);
            }

            // 非 faststart MP4 的 moov 位于 mdat 之后：优先按顶层盒推导出的偏移请求一次，否则回退读取文件尾部 128KB。
            long? followUpStart = null;
            if (nextBoxOffset is > 0 && (totalLength is null || nextBoxOffset.Value < totalLength.Value))
            {
                followUpStart = nextBoxOffset.Value;
            }
            else if (totalLength is > InitialProbeBytes)
            {
                followUpStart = Math.Max(0, totalLength.Value - FollowUpProbeBytes);
            }

            if (followUpStart is not long startOffset)
            {
                return string.Empty;
            }

            var endOffset = totalLength is long total
                ? Math.Min(total - 1, startOffset + FollowUpProbeBytes - 1)
                : startOffset + FollowUpProbeBytes - 1;
            if (endOffset <= startOffset)
            {
                return string.Empty;
            }

            var (tailBytes, _) = await FetchRangeAsync(httpClient, uri, refererUrl, startOffset, endOffset, cancellationToken);
            if (tailBytes.Length < 28)
            {
                return string.Empty;
            }

            if (TryParseMp4DurationFromBytes(tailBytes, out seconds, out _) ||
                TryScanMvhdInBuffer(tailBytes, out seconds))
            {
                return FormatSeconds(seconds);
            }

            return string.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task<(byte[] Data, long? TotalLength)> FetchRangeAsync(
        HttpClient httpClient,
        Uri uri,
        string? refererUrl,
        long start,
        long end,
        CancellationToken cancellationToken)
    {
        using var request = CreateProbeRequest(uri, refererUrl, start, end);
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode != HttpStatusCode.PartialContent && response.StatusCode != HttpStatusCode.OK)
        {
            return ([], null);
        }

        // 若服务器忽略 Range 返回整文件 200 且不是从 0 开始，直接放弃以避免额外流量。
        if (response.StatusCode == HttpStatusCode.OK && start > 0)
        {
            return ([], response.Content.Headers.ContentLength);
        }

        var totalLength = response.Content.Headers.ContentRange?.Length ?? response.Content.Headers.ContentLength;
        var maxBytes = (int)Math.Min(end - start + 1, FollowUpProbeBytes);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[maxBytes];
        var offset = 0;
        while (offset < maxBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, maxBytes - offset), cancellationToken);
            if (read <= 0)
            {
                break;
            }
            offset += read;
        }

        return (offset == buffer.Length ? buffer : buffer[..offset], totalLength);
    }

    private static HttpRequestMessage CreateProbeRequest(Uri uri, string? refererUrl, long? rangeStart, long? rangeEnd)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (rangeStart is long start && rangeEnd is long end)
        {
            request.Headers.Range = new RangeHeaderValue(start, end);
        }

        if (!string.IsNullOrWhiteSpace(refererUrl) && Uri.TryCreate(refererUrl, UriKind.Absolute, out var referer))
        {
            request.Headers.Referrer = referer;
        }

        return request;
    }

    /// <summary>从 ISO BMFF (MP4) 字节前缀解析 moov -> mvhd 时长；若 moov 在后续偏移，通过 nextBoxOffset 返回建议 Range 起点。</summary>
    public static bool TryParseMp4DurationFromBytes(ReadOnlySpan<byte> data, out double seconds, out long? nextBoxOffset)
    {
        seconds = 0;
        nextBoxOffset = null;
        var offset = 0;
        while (offset + 8 <= data.Length)
        {
            if (!TryReadBoxHeader(data, offset, out var boxType, out var boxSize, out var headerSize))
            {
                break;
            }

            if (boxType == 0x6D6F6F76) // "moov"
            {
                var contentStart = offset + headerSize;
                var availableEnd = boxSize == 0
                    ? data.Length
                    : (int)Math.Min(data.Length, offset + boxSize);
                if (availableEnd > contentStart && TryParseMoovChildren(data[contentStart..availableEnd], out seconds))
                {
                    return true;
                }

                // moov 已在缓冲区开始但被截断：提示从当前盒起点继续读取。
                nextBoxOffset = offset;
                return false;
            }

            if (boxSize == 0)
            {
                break;
            }

            var nextOffset = offset + boxSize;
            if (nextOffset > data.Length)
            {
                nextBoxOffset = nextOffset;
                return false;
            }

            offset = (int)nextOffset;
        }

        return false;
    }

    private static bool TryParseMoovChildren(ReadOnlySpan<byte> moovContent, out double seconds)
    {
        seconds = 0;
        var offset = 0;
        while (offset + 8 <= moovContent.Length)
        {
            if (!TryReadBoxHeader(moovContent, offset, out var boxType, out var boxSize, out var headerSize))
            {
                break;
            }

            var contentStart = offset + headerSize;
            if (boxType == 0x6D766864) // "mvhd"
            {
                return TryParseMvhdPayload(moovContent[contentStart..], out seconds);
            }

            if (boxSize == 0 || offset + boxSize > moovContent.Length)
            {
                break;
            }

            offset += (int)boxSize;
        }

        return false;
    }

    /// <summary>针对未对齐顶层盒边界的文件尾部缓冲区，按标准 FullBox 签名（108B v0 / 120B v1）安全扫描 mvhd。</summary>
    public static bool TryScanMvhdInBuffer(ReadOnlySpan<byte> buffer, out double seconds)
    {
        seconds = 0;
        for (var i = 4; i + 24 <= buffer.Length; i++)
        {
            if (buffer[i] != (byte)'m' || buffer[i + 1] != (byte)'v' || buffer[i + 2] != (byte)'h' || buffer[i + 3] != (byte)'d')
            {
                continue;
            }

            var boxSize = BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(i - 4, 4));
            var version = buffer[i + 4];
            var flagsZero = buffer[i + 5] == 0 && buffer[i + 6] == 0 && buffer[i + 7] == 0;
            if (!flagsZero)
            {
                continue;
            }

            var expectedSize = version == 0 ? 108u : (version == 1 ? 120u : 0u);
            if (expectedSize == 0 || boxSize != expectedSize)
            {
                continue;
            }

            if (TryParseMvhdPayload(buffer[(i + 4)..], out var parsed) && parsed is > 0 and <= 86400)
            {
                seconds = parsed;
                return true;
            }
        }

        return false;
    }

    private static bool TryReadBoxHeader(ReadOnlySpan<byte> data, int offset, out uint boxType, out long boxSize, out int headerSize)
    {
        boxType = 0;
        boxSize = 0;
        headerSize = 8;
        if (offset + 8 > data.Length)
        {
            return false;
        }

        var size32 = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        boxType = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset + 4, 4));
        if (size32 == 1)
        {
            if (offset + 16 > data.Length)
            {
                return false;
            }

            var size64 = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset + 8, 8));
            if (size64 < 16 || size64 > long.MaxValue)
            {
                return false;
            }

            boxSize = (long)size64;
            headerSize = 16;
            return true;
        }

        if (size32 == 0)
        {
            boxSize = 0;
            return true;
        }

        if (size32 < 8)
        {
            return false;
        }

        boxSize = size32;
        return true;
    }

    private static bool TryParseMvhdPayload(ReadOnlySpan<byte> payload, out double seconds)
    {
        seconds = 0;
        if (payload.Length < 20)
        {
            return false;
        }

        var version = payload[0];
        if (version == 0)
        {
            if (payload.Length < 20)
            {
                return false;
            }

            var timescale = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(12, 4));
            var duration = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(16, 4));
            if (timescale == 0 || duration == 0 || duration == uint.MaxValue)
            {
                return false;
            }

            seconds = duration / (double)timescale;
            return double.IsFinite(seconds) && seconds > 0;
        }

        if (version == 1)
        {
            if (payload.Length < 32)
            {
                return false;
            }

            var timescale = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(20, 4));
            var duration = BinaryPrimitives.ReadUInt64BigEndian(payload.Slice(24, 8));
            if (timescale == 0 || duration == 0 || duration == ulong.MaxValue)
            {
                return false;
            }

            seconds = duration / (double)timescale;
            return double.IsFinite(seconds) && seconds > 0;
        }

        return false;
    }
}
