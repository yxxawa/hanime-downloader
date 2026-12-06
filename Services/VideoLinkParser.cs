using System.Text.RegularExpressions;
using System.Web;

namespace Hanime1Downloader.CSharp.Services;

/// <summary>从搜索栏输入中识别站点视频链接并提取视频 ID；纯数字关键词始终按普通搜索处理。</summary>
public static partial class VideoLinkParser
{
    private static readonly string[] BuiltInHosts =
    [
        "hanime1.me",
        "hanime1.com",
        "hanimeone.me",
        "javchu.com"
    ];

    [GeneratedRegex(@"https?://[^\s<>""'）)】》]+", RegexOptions.IgnoreCase)]
    private static partial Regex HttpUrlRegex();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsOnlyRegex();

    public static bool TryExtractVideoId(
        string? input,
        IEnumerable<string?>? extraHosts,
        out string videoId)
    {
        videoId = string.Empty;
        var text = input?.Trim();
        if (string.IsNullOrWhiteSpace(text) || DigitsOnlyRegex().IsMatch(text))
        {
            return false;
        }

        var allowedHosts = BuildAllowedHostSet(extraHosts);

        // 1) 优先匹配输入中的显式 http(s):// URL（支持直接粘贴链接或带前后文字的分享文本）。
        foreach (Match match in HttpUrlRegex().Matches(text))
        {
            var candidate = TrimTrailingPunctuation(match.Value);
            if (TryExtractFromUri(candidate, allowedHosts, out videoId))
            {
                return true;
            }
        }

        // 2) 兼容粘贴无协议头链接（如 hanime1.me/watch?v=409642 或 www.hanime1.me/watch?v=409642）。
        if (!text.Contains("://", StringComparison.Ordinal) &&
            !text.Any(char.IsWhiteSpace) &&
            text.Contains("/watch", StringComparison.OrdinalIgnoreCase))
        {
            var candidate = TrimTrailingPunctuation(text);
            if (TryExtractFromUri("https://" + candidate.TrimStart('/'), allowedHosts, out videoId))
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<string> BuildAllowedHostSet(IEnumerable<string?>? extraHosts)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var builtIn in BuiltInHosts)
        {
            hosts.Add(builtIn);
        }

        if (extraHosts is null)
        {
            return hosts;
        }

        foreach (var raw in extraHosts)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var normalized = SiteSessionContext.NormalizeHost(raw, string.Empty);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                hosts.Add(StripWww(normalized));
            }
        }

        return hosts;
    }

    private static bool TryExtractFromUri(string rawUrl, HashSet<string> allowedHosts, out string videoId)
    {
        videoId = string.Empty;
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        var host = StripWww(uri.IdnHost.TrimEnd('.').ToLowerInvariant());
        if (!allowedHosts.Contains(host))
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (!path.Equals("/watch", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var query = HttpUtility.ParseQueryString(uri.Query);
        var rawId = query["v"]?.Trim();
        if (string.IsNullOrWhiteSpace(rawId) || !DigitsOnlyRegex().IsMatch(rawId))
        {
            return false;
        }

        videoId = rawId;
        return true;
    }

    private static string TrimTrailingPunctuation(string value)
    {
        return value.TrimEnd('.', ',', ';', '!', '?', ')', ']', '}', '>', '，', '。', '！', '？', '；', '）', '】', '》');
    }

    private static string StripWww(string host)
    {
        return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
    }
}
