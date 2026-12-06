using Hanime1Downloader.CSharp.Models;
using Hanime1Downloader.CSharp.Views;
using HtmlAgilityPack;
using System.Text.RegularExpressions;

namespace Hanime1Downloader.CSharp.Services;

public sealed record HanimeAccountIdentity(string UserId, string UserName, string Email);

/// <summary>仅在已通过 Cloudflare 验证且站点明确返回未登录页面或重定向到 /login 时抛出，避免误判为登录失效。</summary>
public sealed class AccountSessionExpiredException(string message) : InvalidOperationException(message);

public sealed class HanimeAccountService
{
    private static readonly Regex UserIdRegex = new(@"/user/(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AccountEditLinkUserIdRegex = new(@"/user/(\d+)/edit\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VideoIdRegex = new(@"(?:[?&](?:v|id|video[_-]?id|videoId)=|/(?:watch|video|videos)(?:/|=))(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SkipPageMaxRegex = new(@"validateNumberInput\(this,\s*\d+,\s*(\d+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PageQueryRegex = new(@"[?&]page=(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly CloudflareWindow _browserWindow;
    // Follow the verified browser origin, not the configured profile's original host.
    private string _siteBase => _siteBaseUri.GetLeftPart(UriPartial.Authority);
    private Uri _siteBaseUri => _browserWindow.SessionBaseUri;
    private string _csrfToken = string.Empty;

    public HanimeAccountService(CloudflareWindow browserWindow, string siteHost)
    {
        _browserWindow = browserWindow;
        // Keep the siteHost parameter for compatibility; the browser owns the session origin.
    }

    /// <summary>读取当前浏览器会话已登录的账号身份；若首页被边缘缓存则回退使用需鉴权的资料编辑页或完整渲染页校验。</summary>
    public async Task<HanimeAccountIdentity> EnsureSessionAccountAsync(
        string? fallbackEmail = null,
        CancellationToken cancellationToken = default,
        string? knownUserId = null,
        string? knownUserName = null)
    {
        var confirmedLoggedOut = false;
        var homeProbe = await ProbeCurrentAccountAsync(cancellationToken);
        var current = homeProbe.Identity;
        confirmedLoggedOut |= homeProbe.ConfirmedLoggedOut;

        if (current is null && !string.IsNullOrWhiteSpace(knownUserId))
        {
            var editProbe = await TryVerifySessionViaAccountEditPageAsync(knownUserId.Trim(), knownUserName, fallbackEmail, cancellationToken);
            current = editProbe.Identity;
            confirmedLoggedOut |= editProbe.ConfirmedLoggedOut;
        }

        if (current is null)
        {
            // 部分站点首页仅在完整渲染后由脚本填充用户信息，回退一次完整浏览器加载再确认。
            var rendered = ValidateHtml(await _browserWindow.FetchHtmlAsync(string.Empty, cancellationToken));
            current = ParseIdentity(rendered.Html);
            if (current is null)
            {
                confirmedLoggedOut |= IsConfirmedLoggedOutResponse(rendered);
                AppLogger.Error("favorites-account",
                    $"完整首页渲染仍未解析到已登录账号: status={rendered.Status}, url={rendered.Url}, htmlLen={rendered.Html?.Length ?? 0}, trigger={ExtractTriggerDiagnosticSnippet(rendered.Html)}");
            }
        }

        if (current is null)
        {
            if (confirmedLoggedOut)
            {
                throw new AccountSessionExpiredException("账号登录状态已失效，请在设置中重新登录绑定账号。");
            }

            throw new InvalidOperationException("暂时无法确认账号登录状态，请稍后重试或在设置中重新登录。");
        }

        // 若当前页面未包含昵称节点，保留已记录的昵称，避免被纯数字 UserId 覆盖。
        if (string.Equals(current.UserName, current.UserId, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(knownUserName) &&
            !string.Equals(knownUserName.Trim(), current.UserId, StringComparison.OrdinalIgnoreCase))
        {
            current = current with { UserName = knownUserName.Trim() };
        }

        var email = !string.IsNullOrWhiteSpace(current.Email)
            ? current.Email
            : await TryFetchAccountEmailAsync(current.UserId, cancellationToken);
        if (!string.IsNullOrWhiteSpace(email))
        {
            return current with { Email = email };
        }

        return string.IsNullOrWhiteSpace(fallbackEmail) ? current : current with { Email = fallbackEmail.Trim() };
    }

    private async Task<(HanimeAccountIdentity? Identity, bool ConfirmedLoggedOut)> TryVerifySessionViaAccountEditPageAsync(
        string knownUserId,
        string? knownUserName,
        string? fallbackEmail,
        CancellationToken cancellationToken)
    {
        // /user/{id}/likes 在部分站点是公开页面，无法证明已登录；
        // /user/{id}/edit 仅本人登录后可访问，未登录会重定向到 /login。
        var editPage = await GetHtmlAsync($"user/{knownUserId}/edit", cancellationToken);
        if (Uri.TryCreate(editPage.Url, UriKind.Absolute, out var finalUri) &&
            finalUri.AbsolutePath.TrimEnd('/').Equals("/login", StringComparison.OrdinalIgnoreCase))
        {
            AppLogger.Error("favorites-account",
                $"通过资料页校验登录态被重定向到登录页: status={editPage.Status}, url={editPage.Url}");
            return (null, true);
        }

        if (editPage.Status < 200 || editPage.Status >= 300)
        {
            AppLogger.Error("favorites-account",
                $"通过资料页校验登录态返回异常状态: status={editPage.Status}, url={editPage.Url}");
            return (null, false);
        }

        var doc = new HtmlDocument();
        doc.LoadHtml(editPage.Html);
        var email = doc.DocumentNode.SelectSingleNode("//input[@name='email']")?.GetAttributeValue("value", string.Empty)?.Trim() ?? string.Empty;
        var parsed = ParseIdentity(editPage.Html);
        if (parsed is not null)
        {
            return (string.IsNullOrWhiteSpace(email) ? parsed : parsed with { Email = email }, false);
        }

        var isGuestTrigger = HasGuestLoginTrigger(doc);
        if (!string.IsNullOrWhiteSpace(email) && !isGuestTrigger)
        {
            var effectiveName = string.IsNullOrWhiteSpace(knownUserName) ? knownUserId : knownUserName.Trim();
            return (new HanimeAccountIdentity(knownUserId, effectiveName, email), false);
        }

        AppLogger.Error("favorites-account",
            $"资料页未解析到已登录账号（当前浏览器可能未登录）: status={editPage.Status}, url={editPage.Url}, title={editPage.Title}, htmlLen={editPage.Html?.Length ?? 0}, trigger={ExtractTriggerDiagnosticSnippet(editPage.Html)}");
        return (null, isGuestTrigger);
    }

    /// <summary>尝试从账号资料页读取邮箱；读取失败时不阻断绑定流程。</summary>
    public async Task<string> TryFetchAccountEmailAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return string.Empty;
        }

        try
        {
            var accountPage = await GetHtmlAsync($"user/{userId}/edit", cancellationToken);
            var doc = new HtmlDocument();
            doc.LoadHtml(accountPage.Html);
            var email = doc.DocumentNode.SelectSingleNode("//input[@name='email']")?.GetAttributeValue("value", string.Empty)?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(email))
            {
                AppLogger.Error("favorites-account",
                    $"资料页未找到邮箱输入框: status={accountPage.Status}, url={accountPage.Url}, htmlLen={accountPage.Html?.Length ?? 0}");
            }
            return email;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CloudflareChallengeException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Info("favorites-account", $"读取账号邮箱跳过: {ex.Message}");
            return string.Empty;
        }
    }

    public async Task<HanimeAccountIdentity?> GetCurrentAccountAsync(CancellationToken cancellationToken = default)
    {
        var probe = await ProbeCurrentAccountAsync(cancellationToken);
        return probe.Identity;
    }

    private async Task<(HanimeAccountIdentity? Identity, bool ConfirmedLoggedOut)> ProbeCurrentAccountAsync(CancellationToken cancellationToken)
    {
        var home = await GetHtmlAsync(string.Empty, cancellationToken);
        var identity = ParseIdentity(home.Html);
        if (identity is null)
        {
            AppLogger.Error("favorites-account",
                $"首页未解析到已登录账号: status={home.Status}, url={home.Url}, title={home.Title}, htmlLen={home.Html?.Length ?? 0}, trigger={ExtractTriggerDiagnosticSnippet(home.Html)}");
            return (null, IsConfirmedLoggedOutResponse(home));
        }

        return (identity, false);
    }

    private static bool IsConfirmedLoggedOutResponse(BrowserFetchResult response)
    {
        if (response.Challenge is not null || CloudflareDetection.IsBlockedResponse(response))
        {
            return false;
        }

        if (Uri.TryCreate(response.Url, UriKind.Absolute, out var uri) &&
            uri.AbsolutePath.TrimEnd('/').Equals("/login", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (response.Status is < 200 or >= 300 || string.IsNullOrWhiteSpace(response.Html))
        {
            return false;
        }

        var doc = new HtmlDocument();
        doc.LoadHtml(response.Html);
        return HasGuestLoginTrigger(doc);
    }

    private static string ExtractTriggerDiagnosticSnippet(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "(empty)";
        var idx = html.IndexOf("user-modal-trigger", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return "(not-found)";
        var start = Math.Max(0, idx - 60);
        var len = Math.Min(html.Length - start, 220);
        return html.Substring(start, len).Replace('\r', ' ').Replace('\n', ' ');
    }

    public async Task<IReadOnlyList<VideoSummary>> FetchFavoriteVideosAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidOperationException("缺少账号用户 ID，无法读取收藏夹。");
        }

        var videos = new List<VideoSummary>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var maxPage = 1;
        for (var page = 1; page <= maxPage && page <= 100; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await GetHtmlAsync($"user/{userId}/likes?page={page}", cancellationToken);
            if (Uri.TryCreate(response.Url, UriKind.Absolute, out var likesFinalUri) &&
                likesFinalUri.AbsolutePath.TrimEnd('/').Equals("/login", StringComparison.OrdinalIgnoreCase))
            {
                throw new AccountSessionExpiredException("账号登录状态已失效，请在设置中重新登录绑定账号。");
            }

            if (response.Status >= 400)
            {
                throw new InvalidOperationException($"读取账号收藏夹失败，HTTP {response.Status}。");
            }

            var pageToken = ExtractHiddenToken(response.Html);
            if (!string.IsNullOrWhiteSpace(pageToken))
            {
                Volatile.Write(ref _csrfToken, pageToken);
            }

            if (page == 1)
            {
                maxPage = ParseMaxPage(response.Html);
            }

            var pageItems = ParseFavoriteVideos(response.Html);
            if (pageItems.Count == 0)
            {
                break;
            }

            foreach (var video in pageItems)
            {
                if (seen.Add(video.VideoId))
                {
                    videos.Add(video);
                }
            }
        }

        return videos;
    }

    public async Task<bool> SetFavoriteAsync(
        string videoId,
        bool shouldBeFavorite,
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId) || string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidOperationException("收藏视频缺少视频 ID 或账号用户 ID。");
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetCsrfTokenAsync(cancellationToken);

            // Han1meViewer 的接口约定：like-status=1 表示取消收藏，空字符串表示收藏。
            var result = await PostWithRecoveryAsync(
                "like",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["like-foreign-id"] = videoId,
                    ["like-status"] = shouldBeFavorite ? string.Empty : "1",
                    ["_token"] = token,
                    ["like-user-id"] = userId,
                    ["like-is-positive"] = "1"
                },
                token,
                cancellationToken);

            if (result is null)
            {
                throw new InvalidOperationException("收藏接口请求未能通过浏览器会话提交。");
            }

            var likeUrl = new Uri(_siteBaseUri, "like").AbsoluteUri;
            if (result.Challenge is { } challenge)
            {
                throw CloudflareDetection.ConfirmedChallenge(likeUrl, challenge);
            }

            if (CloudflareDetection.IsBlockedResponse(result))
            {
                Volatile.Write(ref _csrfToken, string.Empty);
                throw new CloudflareChallengeException("收藏接口被 Cloudflare 挑战拦截，请先完成站点验证。", likeUrl);
            }

            if (Uri.TryCreate(result.Url, UriKind.Absolute, out var finalUri) &&
                finalUri.AbsolutePath.TrimEnd('/').Equals("/login", StringComparison.OrdinalIgnoreCase))
            {
                Volatile.Write(ref _csrfToken, string.Empty);
                throw new AccountSessionExpiredException("账号登录状态已失效，请在设置中重新登录绑定账号。");
            }

            if (result.Status >= 200 && result.Status < 300)
            {
                // Han1meViewer 只判断 HTTP 成功，不要求响应体为 {"success":true}。
                AppLogger.Info("favorites-account", $"收藏接口成功: video={videoId}, favorite={shouldBeFavorite}, status={result.Status}");
                return true;
            }

            if (result.Status == 419 && attempt == 0)
            {
                // CSRF 过期时刷新 Token 自动重试一次。
                Volatile.Write(ref _csrfToken, string.Empty);
                continue;
            }

            if (result.Status is 401 or 419)
            {
                Volatile.Write(ref _csrfToken, string.Empty);
            }

            if (result.Status == 401 || result.Status >= 500)
            {
                Volatile.Write(ref _csrfToken, string.Empty);
                var bodyPreview = FormatDiagnosticPreview(result.Html);
                AppLogger.Error("favorites-account",
                    $"收藏接口返回异常状态: video={videoId}, favorite={shouldBeFavorite}, status={result.Status}, url={result.Url}, body={bodyPreview}");
                var probe = await ProbeCurrentAccountAsync(cancellationToken);
                if (probe.Identity is null && probe.ConfirmedLoggedOut)
                {
                    throw new AccountSessionExpiredException("账号登录状态已失效，请在设置中重新登录绑定账号。");
                }
            }
            else
            {
                AppLogger.Error("favorites-account",
                    $"收藏接口返回非成功状态: video={videoId}, favorite={shouldBeFavorite}, status={result.Status}, url={result.Url}, body={FormatDiagnosticPreview(result.Html)}");
            }

            throw new InvalidOperationException($"收藏接口请求失败，HTTP {result.Status}。");
        }

        throw new InvalidOperationException("收藏接口请求失败，CSRF 令牌刷新后仍未通过。");
    }

    private async Task<BrowserFetchResult?> PostWithRecoveryAsync(
        string relativeUrl,
        IReadOnlyDictionary<string, string> formFields,
        string? csrfToken,
        CancellationToken cancellationToken)
    {
        var result = await _browserWindow.PostFormInPageAsync(relativeUrl, formFields, csrfToken, cancellationToken);
        if (result is not null)
        {
            return result;
        }

        if (await _browserWindow.TryRecoverPageContextAsync(cancellationToken))
        {
            return await _browserWindow.PostFormInPageAsync(relativeUrl, formFields, csrfToken, cancellationToken);
        }

        return null;
    }

    private async Task<string> GetCsrfTokenAsync(CancellationToken cancellationToken)
    {
        var cached = Volatile.Read(ref _csrfToken);
        if (!string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        var home = await GetHtmlAsync(string.Empty, cancellationToken);
        var fresh = ExtractHiddenToken(home.Html);
        if (string.IsNullOrWhiteSpace(fresh))
        {
            throw new InvalidOperationException("未能获取账号 CSRF Token，请重新绑定账号。");
        }

        Volatile.Write(ref _csrfToken, fresh);
        return fresh;
    }
    private async Task<BrowserFetchResult> GetHtmlAsync(string relativeUrl, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!await _browserWindow.HasValidSessionCookiesAsync(cancellationToken))
        {
            throw new CloudflareChallengeException("当前站点没有有效的验证 Cookie，请先完成 Cloudflare 验证。", new Uri(_siteBaseUri, relativeUrl).AbsoluteUri);
        }

        var targetUrl = new Uri(_siteBaseUri, relativeUrl).AbsoluteUri;
        BrowserFetchResult? blockedResponse = null;
        var inPage = await _browserWindow.TryFetchHtmlInPageAsync(relativeUrl, cancellationToken);
        if (inPage is not null)
        {
            if (inPage.Challenge is { } challenge)
                throw CloudflareDetection.ConfirmedChallenge(targetUrl, challenge);
            if (!CloudflareDetection.IsBlockedResponse(inPage))
            {
                return inPage;
            }

            blockedResponse = inPage;
        }

        try
        {
            if (await _browserWindow.TryRecoverPageContextAsync(cancellationToken))
            {
                inPage = await _browserWindow.TryFetchHtmlInPageAsync(relativeUrl, cancellationToken);
                if (inPage is not null)
                {
                    if (inPage.Challenge is { } challenge)
                        throw CloudflareDetection.ConfirmedChallenge(targetUrl, challenge);
                    if (!CloudflareDetection.IsBlockedResponse(inPage))
                    {
                        return inPage;
                    }

                    blockedResponse = inPage;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not CloudflareChallengeException)
        {
            AppLogger.Info("http", $"账号页面上下文恢复失败: {relativeUrl} {ex.Message}");
        }

        try
        {
            return ValidateHtml(await _browserWindow.FetchHtmlAsync(relativeUrl, cancellationToken));
        }
        catch (Exception ex) when (blockedResponse is not null &&
                                   ex is not OperationCanceledException && ex is not CloudflareChallengeException)
        {
            AppLogger.Info("cloudflare", $"账号页面导航失败，保留拦截响应交给验证流程: {relativeUrl} {ex.Message}");
            return ValidateHtml(blockedResponse);
        }
    }

    private static BrowserFetchResult ValidateHtml(BrowserFetchResult response)
    {
        if (response.Challenge is { } challenge)
            throw CloudflareDetection.ConfirmedChallenge(response.Url, challenge);
        if (CloudflareDetection.IsBlockedResponse(response))
        {
            throw new CloudflareChallengeException("请求返回 HTTP 403 或 Cloudflare 挑战页，请先完成站点验证后重试。", response.Url);
        }

        return response;
    }

    private List<VideoSummary> ParseFavoriteVideos(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var wrappers = doc.DocumentNode.SelectNodes("//div[starts-with(@class, 'user-tab-item-wrapper')]")?.ToList() ?? [];
        var videos = new List<VideoSummary>(wrappers.Count);

        foreach (var wrapper in wrappers)
        {
            var linkNode = wrapper.SelectSingleNode(".//a[@href or @data-href or @data-url]")
                ?? wrapper.SelectSingleNode(".//*[@data-video-id or @data-id]");
            var href = ReadLinkValue(linkNode ?? wrapper);
            if (!TryExtractVideoId(linkNode, href, out var videoId))
            {
                continue;
            }

            var coverNode = wrapper.SelectSingleNode(".//img[@src or @data-src or @data-original or @data-lazy-src]")
                ?? linkNode?.SelectSingleNode(".//img[@src or @data-src or @data-original or @data-lazy-src]");
            var title = ExtractTitle(wrapper, videoId);
            var duration = string.Empty;
            foreach (var durationNode in wrapper.SelectNodes(".//*[contains(@class, 'card-mobile-duration') or contains(@class, 'duration')]")?.ToList() ?? [])
            {
                duration = VideoDurationProber.NormalizeDurationText(HtmlEntity.DeEntitize(durationNode.InnerText ?? string.Empty));
                if (!string.IsNullOrWhiteSpace(duration))
                {
                    break;
                }
            }
            videos.Add(new VideoSummary
            {
                VideoId = videoId,
                Title = title,
                Url = $"{_siteBase}/watch?v={videoId}",
                CoverUrl = ExtractCoverUrl(coverNode),
                Duration = duration
            });
        }

        return videos;
    }

    private string ExtractTitle(HtmlNode wrapper, string videoId)
    {
        foreach (var selector in new[]
        {
            ".//div[contains(@class, 'title')]",
            ".//h4[contains(@class, 'video-title')]",
            ".//h1",
            ".//h2",
            ".//h3",
            ".//h4"
        })
        {
            var title = ToDisplayText(wrapper.SelectSingleNode(selector)?.InnerText);
            if (IsUsableTitle(title, videoId))
            {
                return title;
            }
        }

        foreach (var node in wrapper.SelectNodes(".//*[@data-title or @data-name or @title or @aria-label or @alt]")?.ToList() ?? [])
        {
            foreach (var attribute in new[] { "data-title", "data-name", "title", "aria-label", "alt" })
            {
                var title = ToDisplayText(node.GetAttributeValue(attribute, string.Empty));
                if (IsUsableTitle(title, videoId))
                {
                    return title;
                }
            }
        }

        return $"视频 {videoId}";
    }

    private string ExtractCoverUrl(HtmlNode? coverNode)
    {
        if (coverNode is null)
        {
            return string.Empty;
        }

        foreach (var attribute in new[] { "src", "data-src", "data-original", "data-lazy-src" })
        {
            var value = HtmlEntity.DeEntitize(coverNode.GetAttributeValue(attribute, string.Empty)).Trim();
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (value.StartsWith("//", StringComparison.Ordinal))
            {
                return "https:" + value;
            }

            return Uri.TryCreate(_siteBaseUri, value, out var absolute) ? absolute.ToString() : value;
        }

        return string.Empty;
    }

    private static bool TryExtractVideoId(HtmlNode? linkNode, string href, out string videoId)
    {
        foreach (var attribute in new[] { "data-video-id", "data-video", "video-id", "data-id", "data-v" })
        {
            var value = linkNode?.GetAttributeValue(attribute, string.Empty);
            if (!string.IsNullOrWhiteSpace(value) && value.All(char.IsDigit))
            {
                videoId = value;
                return true;
            }
        }

        var match = VideoIdRegex.Match(HtmlEntity.DeEntitize(href ?? string.Empty));
        if (match.Success)
        {
            videoId = match.Groups[1].Value;
            return true;
        }

        videoId = string.Empty;
        return false;
    }

    private static string ReadLinkValue(HtmlNode node)
    {
        foreach (var attribute in new[] { "href", "data-href", "data-url", "data-link", "url" })
        {
            var value = node.GetAttributeValue(attribute, string.Empty);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return string.Empty;
    }

    private static string ExtractHiddenToken(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var input = doc.DocumentNode.SelectSingleNode("//input[@name='_token']");
        if (input is not null)
        {
            return input.GetAttributeValue("value", string.Empty)?.Trim() ?? string.Empty;
        }

        return doc.DocumentNode.SelectSingleNode("//meta[@name='csrf-token']")?.GetAttributeValue("content", string.Empty)?.Trim() ?? string.Empty;
    }

    private static string FormatDiagnosticPreview(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(empty)";
        var compact = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return compact.Length <= 200 ? compact : compact[..200] + "...";
    }

    private static bool HasGuestLoginTrigger(HtmlDocument doc)
    {
        var triggers = doc.DocumentNode.SelectNodes("//*[@id='user-modal-trigger']")?.ToList();
        if (triggers is null || triggers.Count == 0)
        {
            return false;
        }

        foreach (var trigger in triggers)
        {
            var href = trigger.GetAttributeValue("href", string.Empty);
            if (UserIdRegex.IsMatch(href))
            {
                return false;
            }

            var nestedHref = trigger.SelectSingleNode(".//a[@href]")?.GetAttributeValue("href", string.Empty) ?? string.Empty;
            if (UserIdRegex.IsMatch(nestedHref))
            {
                return false;
            }
        }

        return triggers.Any(trigger =>
        {
            var href = trigger.GetAttributeValue("href", string.Empty);
            var nestedHref = trigger.SelectSingleNode(".//a[@href]")?.GetAttributeValue("href", string.Empty) ?? string.Empty;
            return IsLoginHref(href) || IsLoginHref(nestedHref);
        });
    }

    private static bool IsLoginHref(string? href)
    {
        if (string.IsNullOrWhiteSpace(href)) return false;
        var trimmed = href.Trim();
        if (trimmed.Equals("/login", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("/login", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               uri.AbsolutePath.TrimEnd('/').Equals("/login", StringComparison.OrdinalIgnoreCase);
    }

    private static HanimeAccountIdentity? ParseIdentity(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        string? userId = null;
        var sawGuestLoginTrigger = false;

        // 优先检查所有 #user-modal-trigger 节点（桌面端/移动端布局可能存在多个或外层包裹链接）。
        foreach (var trigger in doc.DocumentNode.SelectNodes("//*[@id='user-modal-trigger']")?.ToList() ?? [])
        {
            var href = trigger.GetAttributeValue("href", string.Empty);
            var match = UserIdRegex.Match(href);
            if (match.Success)
            {
                userId = match.Groups[1].Value;
                break;
            }

            var nestedHref = trigger.SelectSingleNode(".//a[@href]")?.GetAttributeValue("href", string.Empty) ?? string.Empty;
            var nestedMatch = UserIdRegex.Match(nestedHref);
            if (nestedMatch.Success)
            {
                userId = nestedMatch.Groups[1].Value;
                break;
            }

            if (IsLoginHref(href) || IsLoginHref(nestedHref))
            {
                sawGuestLoginTrigger = true;
            }
        }

        // 站点导航栏已明确显示未登录（href="/login"）时，绝不回退匹配正文里的公开用户链接。
        if (string.IsNullOrWhiteSpace(userId) && sawGuestLoginTrigger)
        {
            return null;
        }

        // 回退：仅匹配本人登录后可见的 /user/{id}/edit 链接（不匹配公开页也有的 /likes 或 /playlists）。
        if (string.IsNullOrWhiteSpace(userId))
        {
            foreach (var link in doc.DocumentNode.SelectNodes("//a[@href]")?.ToList() ?? [])
            {
                var href = link.GetAttributeValue("href", string.Empty);
                var match = AccountEditLinkUserIdRegex.Match(href);
                if (match.Success)
                {
                    userId = match.Groups[1].Value;
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        var userName = doc.DocumentNode.SelectNodes("//*[@id='user-modal-name']")
            ?.Select(node => ToDisplayText(node.InnerText))
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text))
            ?? string.Empty;
        return new HanimeAccountIdentity(userId, string.IsNullOrWhiteSpace(userName) ? userId : userName, string.Empty);
    }

    private static int ParseMaxPage(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var skipInput = doc.DocumentNode.SelectSingleNode("//input[@id='skip-page-input']");
        var skipMatch = SkipPageMaxRegex.Match(skipInput?.GetAttributeValue("oninput", string.Empty) ?? string.Empty);
        if (skipMatch.Success && int.TryParse(skipMatch.Groups[1].Value, out var skipMax))
        {
            return Math.Max(1, skipMax);
        }

        var maxPage = 1;
        foreach (var link in doc.DocumentNode.SelectNodes("//ul[contains(@class,'pagination')]//a[contains(@class,'page-link')]")?.ToList() ?? [])
        {
            var match = PageQueryRegex.Match(link.GetAttributeValue("href", string.Empty));
            if (match.Success && int.TryParse(match.Groups[1].Value, out var page))
            {
                maxPage = Math.Max(maxPage, page);
            }
        }

        return maxPage;
    }

    private static bool IsUsableTitle(string title, string videoId)
    {
        var normalized = ToDisplayText(title);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        var compact = normalized.Replace(" ", string.Empty, StringComparison.Ordinal);
        return !compact.Equals(videoId, StringComparison.OrdinalIgnoreCase) &&
               !compact.Equals($"视频{videoId}", StringComparison.OrdinalIgnoreCase) &&
               !compact.Equals($"video{videoId}", StringComparison.OrdinalIgnoreCase);
    }

    private static string ToDisplayText(string? value)
    {
        var decoded = HtmlEntity.DeEntitize(value ?? string.Empty).Trim();
        return SimplifiedChineseConverter.ToSimplified(string.Join(" ", decoded.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
    }
}