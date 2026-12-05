using Hanime1Downloader.CSharp.Models;

namespace Hanime1Downloader.CSharp.Services;

/// <summary>
/// Cloudflare 挑战页识别的统一入口（HanimeApiClient 与 CloudflareWindow 共用）。
/// 判定原则：
///  1. 确定性信号：window._cf_chl_opt / 标题以 "Just a moment" 开头；
///  2. Cloudflare 原文标语保留为强标记；
///  3. 弱标记必须成对出现（challenge-form + Just a moment），避免真实页面内联脚本误判；
///  4. cf-mitigated 只作为受信任来源的真实响应头使用，不匹配 HTML 里的同名文本。
/// </summary>
public static class CloudflareDetection
{
    public const string ChallengeHeaderName = "cf-mitigated";

    public static bool IsChallengeHeader(string? value) =>
        string.Equals(value?.Trim(), "challenge", StringComparison.OrdinalIgnoreCase);

    internal static CloudflareChallengeException ConfirmedChallenge(string requestUrl, CloudflareChallengeObservation observation) =>
        new("检测到 Cloudflare 挑战，请在验证窗口完成站点验证。", requestUrl, observation);

    /// <summary>HTTP 403 或挑战页均不能作为正常业务响应，交给浏览器恢复或验证流程。</summary>
    public static bool IsBlockedResponse(BrowserFetchResult response) =>
        response.Challenge is not null || response.Status == 403 || IsChallengePage(response.Html, response.Title);

    public static bool IsChallengePage(string? html, string? title = null) =>
        FindChallengeMarker(html, title) is not null;

    /// <summary>返回命中的标记名（用于诊断日志）；未命中返回 null。</summary>
    public static string? FindChallengeMarker(string? html, string? title = null)
    {
        if (!string.IsNullOrWhiteSpace(title) &&
            title.StartsWith("Just a moment", StringComparison.OrdinalIgnoreCase))
        {
            return "title=Just a moment";
        }

        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        if (html.Contains("window._cf_chl_opt", StringComparison.OrdinalIgnoreCase))
        {
            return "window._cf_chl_opt";
        }

        if (html.Contains("Performing security verification", StringComparison.OrdinalIgnoreCase))
        {
            return "Performing security verification";
        }

        if (html.Contains("Enable JavaScript and cookies to continue", StringComparison.OrdinalIgnoreCase))
        {
            return "Enable JavaScript and cookies to continue";
        }

        var hasChallengeForm = html.Contains("challenge-form", StringComparison.OrdinalIgnoreCase);
        var hasJustAMoment = html.Contains("Just a moment", StringComparison.OrdinalIgnoreCase);
        if (hasChallengeForm && hasJustAMoment)
        {
            return "challenge-form + Just a moment";
        }

        return null;
    }

    /// <summary>截取标记附近的一小段 HTML 上下文（≤160 字符），仅用于日志排查。</summary>
    public static string BuildContextSnippet(string? html, string? marker)
    {
        if (string.IsNullOrWhiteSpace(html) || string.IsNullOrWhiteSpace(marker))
        {
            return string.Empty;
        }

        var searchToken = marker switch
        {
            "title=Just a moment" => "Just a moment",
            "challenge-form + Just a moment" => "challenge-form",
            _ => marker
        };

        var index = html.IndexOf(searchToken, StringComparison.OrdinalIgnoreCase);
        if (index < 0 && marker == "challenge-form + Just a moment")
        {
            index = html.IndexOf("Just a moment", StringComparison.OrdinalIgnoreCase);
        }

        if (index < 0)
        {
            return string.Empty;
        }

        var start = Math.Max(0, index - 60);
        var length = Math.Min(160, html.Length - start);
        return html.Substring(start, length).Replace('\r', ' ').Replace('\n', ' ');
    }
}
