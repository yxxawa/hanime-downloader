using Hanime1Downloader.CSharp.Models;
using Hanime1Downloader.CSharp.Views;
using HtmlAgilityPack;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace Hanime1Downloader.CSharp.Services;

public sealed partial class HanimeApiClient
{

    /// <summary>
    /// 尝试仅用 download 页构建详情（源 + 标题 + 封面）。
    /// 解析不到源时返回 null（由调用方回落 watch 页）；挑战/403 等异常直接传播，
    /// 走与 watch 页相同的 Cloudflare 恢复流程，避免双重等待。
    /// </summary>
    private async Task<VideoDetails?> TryLoadFromDownloadPageAsync(string videoId, VideoDetailsLoadOptions loadOptions, CancellationToken cancellationToken, bool forceRefresh)
    {
        var downloadResponse = await FetchHtmlAsync($"download?v={videoId}", cancellationToken, forceRefresh);
        EnsureNotBlocked(downloadResponse);

        var details = new VideoDetails
        {
            VideoId = videoId,
            Title = ParseDownloadPageTitle(downloadResponse.Title, videoId),
            Url = $"{_siteBase}/watch?v={videoId}",
            LoadOptions = loadOptions
        };
        AppendSourcesFromDownloadPage(details.Sources, downloadResponse.Html);

        if (loadOptions.HasFlag(VideoDetailsLoadOptions.Cover))
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(downloadResponse.Html);
            var coverNode = doc.DocumentNode.SelectSingleNode("//*[@property='og:image']")
                            ?? doc.DocumentNode.SelectSingleNode("//meta[@name='og:image']");
            details.CoverUrl = ExtractCoverUrl(coverNode);
        }

        if (details.Sources.Count == 0)
        {
            // 下载页未能解析到源（布局变化或异常页）：让调用方回落 watch 页。
            Debug.WriteLine($"[details] download-page has no sources, fallback to watch: {videoId}");
            return null;
        }

        details.Sources = details.Sources
            .DistinctBy(item => item.Url)
            .OrderByDescending(item => item.Quality)
            .ThenBy(item => item.Type.Contains("mp4", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();
        Debug.WriteLine($"[details] loaded from download page: {videoId} sources={details.Sources.Count} bytes={downloadResponse.Html.Length}");
        AppLogger.InfoThrottled("details", $"轻量加载 download 页: {videoId} sources={details.Sources.Count} bytes={downloadResponse.Html.Length}", TimeSpan.FromSeconds(3));
        return details;
    }

    /// <summary>清洗 download 页标题："下載 XXX - H動漫/裏番/線上看 - Hanime1.me" → "XXX"。</summary>
    private static string ParseDownloadPageTitle(string? rawTitle, string videoId)
    {
        var title = HtmlEntity.DeEntitize(rawTitle ?? string.Empty).Trim();
        // 站点标题中的分隔符是 &amp;nbsp;（ ），统一替换为普通空格后再处理。
        title = title.Replace(' ', ' ');
        if (title.StartsWith("下載 ", StringComparison.OrdinalIgnoreCase))
        {
            title = title[3..].Trim();
        }
        else if (title.StartsWith("下载 ", StringComparison.OrdinalIgnoreCase))
        {
            title = title[3..].Trim();
        }

        var separatorIndex = title.IndexOf(" - ", StringComparison.OrdinalIgnoreCase);
        if (separatorIndex > 0)
        {
            title = title[..separatorIndex].Trim();
        }

        return ToDisplayText(title, $"视频 {videoId}");
    }

    private VideoDetails ParseWatchDetails(string videoId, BrowserFetchResult watchResponse, VideoDetailsLoadOptions loadOptions)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(watchResponse.Html);

        var titleNode = doc.DocumentNode.SelectSingleNode("//*[@id='shareBtn-title']")
                        ?? doc.DocumentNode.SelectSingleNode("//title");
        var title = ToDisplayText(titleNode?.InnerText?.Trim(), $"视频 {videoId}");

        var details = new VideoDetails
        {
            VideoId = videoId,
            Title = title,
            Url = $"{_siteBase}/watch?v={videoId}",
            LoadOptions = loadOptions
        };

        // 作者在播放页头部（#video-artist-name）独立展示，不以加载选项为条件。
        // 解析不到时沿用项目已有的 [作者] / 【作者】 标题前缀规则，确保作者区与作者作品页有可用的检索词。
        var artistNode = doc.DocumentNode.SelectSingleNode("//*[@id='video-artist-name']");
        var authorQuery = HtmlEntity.DeEntitize(artistNode?.InnerText?.Trim() ?? string.Empty);
        if (string.IsNullOrWhiteSpace(authorQuery))
        {
            authorQuery = DownloadNaming.InferAuthor(HtmlEntity.DeEntitize(titleNode?.InnerText ?? string.Empty));
        }
        details.AuthorQueryName = authorQuery.Trim();
        details.AuthorName = ToDisplayText(details.AuthorQueryName);

        if (loadOptions.HasFlag(VideoDetailsLoadOptions.Cover))
        {
            var coverNode = doc.DocumentNode.SelectSingleNode("//*[@property='og:image']")
                            ?? doc.DocumentNode.SelectSingleNode("//meta[@name='og:image']")
                            ?? doc.DocumentNode.SelectSingleNode("//img[contains(@class, 'plyr__poster') or contains(@class, 'cover') or contains(@class, 'poster')]");
            details.CoverUrl = ExtractCoverUrl(coverNode);
        }

        if (loadOptions.HasFlag(VideoDetailsLoadOptions.Meta))
        {
            var infoPanel = doc.DocumentNode.SelectSingleNode("//div[contains(@class, 'video-description-panel')]");
            var infoText = HtmlEntity.DeEntitize(infoPanel?.InnerText?.Trim() ?? string.Empty);
            details.UploadDate = ToDisplayText(ExtractFirstMatch(infoText, DateRegex()));
            details.Views = ToDisplayText(ExtractFirstMatch(infoText, ViewsRegex()));
            details.Duration = ExtractWatchDuration(doc, videoId, infoText);
            details.Likes = ExtractLikesText(doc.DocumentNode.SelectSingleNode("//*[@id='video-like-btn']"));
            details.Description = ToDisplayText(doc.DocumentNode.SelectSingleNode("//div[contains(@class, 'video-caption-text')]")?.InnerText?.Trim());
        }

        if (loadOptions.HasFlag(VideoDetailsLoadOptions.Tags))
        {
            // 保留站点原始标签作为检索词（如“無碼”）；仅在界面展示时转换为简体。
            details.Tags = doc.DocumentNode.SelectNodes("//*[contains(@class, 'single-video-tag')]//a[@href]")?
                .Select(node => HtmlEntity.DeEntitize(node.InnerText.Trim()).TrimStart('#'))
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .Distinct()
                .ToList() ?? [];
        }

        if (loadOptions.HasFlag(VideoDetailsLoadOptions.RelatedVideos))
        {
            details.RelatedVideos = ParseRelatedVideos(doc, videoId);
        }

        if (loadOptions.HasFlag(VideoDetailsLoadOptions.Sources))
        {
            AppendSourcesFromWatchPage(details.Sources, doc, watchResponse.Html);
        }
        return details;
    }

    private VideoDetails MergeDownloadSources(VideoDetails details, string downloadHtml)
    {
        AppendSourcesFromDownloadPage(details.Sources, downloadHtml);
        return details;
    }

    private List<VideoSummary> ParseRelatedVideos(HtmlDocument doc, string currentVideoId)
    {
        var results = new List<VideoSummary>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var itemNodes = new List<HtmlNode>();
        var relatedRoots = doc.DocumentNode.SelectNodes(
            "//*[self::div or self::section or self::ul or self::ol or self::aside or self::article][" +
            "contains(@class, 'related-watch-wrap') or contains(@class, 'related-video') or " +
            "contains(@class, 'video-related') or contains(@class, 'recommend') or " +
            "contains(@class, 'recommendation') or contains(@class, 'home-rows-videos-wrapper')]")?.ToList() ?? [];

        foreach (var root in relatedRoots)
        {
            if (TryExtractVideoId(root, ReadLinkValue(root), out _))
            {
                itemNodes.Add(root);
            }

            var links = root.SelectNodes(".//a[@href or @data-href or @data-url or @data-video-id or @data-id]")?.ToList() ?? [];
            var linkIds = links
                .Where(link => TryExtractVideoId(link, ReadLinkValue(link), out _))
                .Select(link =>
                {
                    TryExtractVideoId(link, ReadLinkValue(link), out var id);
                    return id;
                })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (linkIds.Count == 1 && root.GetAttributeValue("class", string.Empty).Contains("related-watch-wrap", StringComparison.OrdinalIgnoreCase))
            {
                itemNodes.Add(root);
                continue;
            }

            foreach (var link in links)
            {
                var item = FindRelatedCard(link, root);
                if (!itemNodes.Contains(item))
                {
                    itemNodes.Add(item);
                }
            }
        }

        if (itemNodes.Count == 0)
        {
            var fallbackLinks = doc.DocumentNode.SelectNodes("//a[@href or @data-href or @data-url or @data-video-id or @data-id]")?.ToList() ?? [];
            foreach (var link in fallbackLinks)
            {
                if (!TryExtractVideoId(link, ReadLinkValue(link), out var id) ||
                    string.Equals(id, currentVideoId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var item = FindRelatedCard(link, doc.DocumentNode);
                if (!itemNodes.Contains(item))
                {
                    itemNodes.Add(item);
                }
            }
        }

        foreach (var item in itemNodes)
        {
            var linkNode = FindLinkNode(item) ?? item.SelectSingleNode(".//a[@href or @data-href or @data-url or @data-video-id or @data-id]");
            var href = ReadLinkValue(linkNode ?? item);
            if (!TryExtractVideoId(linkNode ?? item, href, out var videoId) ||
                string.Equals(videoId, currentVideoId, StringComparison.OrdinalIgnoreCase) ||
                !seen.Add(videoId))
            {
                continue;
            }

            var title = ExtractCardTitle(item, linkNode, videoId, new[]
            {
                ".//div[contains(@class, 'home-rows-videos-title')]",
                ".//div[contains(@class, 'card-mobile-title')]",
                ".//*[contains(@class, 'related-title')]",
                ".//*[contains(@class, 'video-name')]"
            });
            var coverNode = item.SelectSingleNode(".//img[@src or @data-src or @data-original or @data-lazy-src]");
            results.Add(new VideoSummary
            {
                VideoId = videoId,
                Title = title,
                Url = $"{_siteBase}/watch?v={videoId}",
                CoverUrl = ExtractCoverUrl(coverNode),
                Duration = ExtractCardDuration(item)
            });
        }

        return results;
    }

    private static HtmlNode FindRelatedCard(HtmlNode link, HtmlNode root)
    {
        HtmlNode? nearestBlock = null;
        for (var current = link; current is not null && !ReferenceEquals(current, root); current = current.ParentNode)
        {
            if (current.Name is "div" or "li" or "article" or "section")
            {
                nearestBlock ??= current;
                var className = current.GetAttributeValue("class", string.Empty);
                if (className.Contains("card", StringComparison.OrdinalIgnoreCase) ||
                    className.Contains("video", StringComparison.OrdinalIgnoreCase) ||
                    className.Contains("related", StringComparison.OrdinalIgnoreCase) ||
                    className.Contains("recommend", StringComparison.OrdinalIgnoreCase) ||
                    className.Contains("item", StringComparison.OrdinalIgnoreCase) ||
                    className.Contains("tile", StringComparison.OrdinalIgnoreCase) ||
                    className.Contains("watch", StringComparison.OrdinalIgnoreCase))
                {
                    return current;
                }
            }
        }

        return nearestBlock ?? link;
    }

    private void AppendSourcesFromWatchPage(List<VideoSource> sources, HtmlDocument doc, string html)
    {
        var sourceNodes = doc.DocumentNode.SelectNodes("//video[@id='player']//source")?.ToList()
                          ?? new List<HtmlNode>();
        foreach (var source in sourceNodes)
        {
            var src = source.GetAttributeValue("src", string.Empty);
            if (string.IsNullOrWhiteSpace(src))
            {
                continue;
            }

            AppendSource(
                sources,
                src,
                ParseQuality(source.GetAttributeValue("size", string.Empty)),
                source.GetAttributeValue("type", "video/mp4"));
        }

        foreach (Match match in SourceRegex().Matches(html))
        {
            AppendSource(sources, match.Value);
        }

        foreach (Match match in JsSourceRegex().Matches(html))
        {
            AppendSource(sources, match.Groups[1].Value);
        }

        foreach (Match match in ScriptUrlRegex().Matches(html))
        {
            AppendSource(sources, match.Groups[1].Value);
        }
    }

    private void AppendSourcesFromDownloadPage(List<VideoSource> sources, string downloadHtml)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(downloadHtml);

        var dataUrlNodes = doc.DocumentNode.SelectNodes("//a[@data-url]")?.ToList() ?? new List<HtmlNode>();
        foreach (var node in dataUrlNodes)
        {
            var dataUrl = node.GetAttributeValue("data-url", string.Empty);
            // 多个清晰度按钮可能共用父节点，优先使用当前按钮自己的标注。
            var quality = ParseQualityFromText(node.InnerText) ?? ParseQualityFromText(node.ParentNode?.InnerText ?? string.Empty);
            AppendSource(sources, dataUrl, quality);
        }

        var hrefNodes = doc.DocumentNode.SelectNodes("//a[@href]")?.ToList() ?? new List<HtmlNode>();
        foreach (var node in hrefNodes)
        {
            var href = node.GetAttributeValue("href", string.Empty);
            if (!LooksLikeMediaUrl(href))
            {
                continue;
            }

            var quality = ParseQualityFromText(node.InnerText);
            AppendSource(sources, href, quality);
        }

        var sourceNodes = doc.DocumentNode.SelectNodes("//video//source[@src]")?.ToList() ?? new List<HtmlNode>();
        foreach (var node in sourceNodes)
        {
            var src = node.GetAttributeValue("src", string.Empty);
            var quality = ParseQuality(node.GetAttributeValue("size", string.Empty));
            AppendSource(sources, src, quality, node.GetAttributeValue("type", string.Empty));
        }

        foreach (Match match in SourceRegex().Matches(downloadHtml))
        {
            AppendSource(sources, match.Value);
        }

        foreach (Match match in DownloadUrlRegex().Matches(downloadHtml))
        {
            AppendSource(sources, match.Groups[1].Value);
        }
    }

    private void AppendSource(List<VideoSource> sources, string rawUrl, int? quality = null, string? type = null)
    {
        var decoded = HttpUtility.HtmlDecode(rawUrl ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(decoded))
        {
            return;
        }

        var hintedByType = !string.IsNullOrWhiteSpace(type) && type.Contains("video", StringComparison.OrdinalIgnoreCase);
        if (!hintedByType && !LooksLikeMediaUrl(decoded))
        {
            return;
        }

        var url = NormalizeUrl(decoded);
        if (sources.Any(item => item.Url == url))
        {
            return;
        }

        sources.Add(new VideoSource
        {
            Url = url,
            Type = string.IsNullOrWhiteSpace(type)
                ? (url.Contains("m3u8", StringComparison.OrdinalIgnoreCase) ? "application/x-mpegURL" : "video/mp4")
                : type,
            Quality = quality ?? ParseQualityFromText(url) ?? 0
        });
    }

    private static bool LooksLikeMediaUrl(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        var lowered = rawUrl.Trim().ToLowerInvariant();
        if (lowered.Contains("cdnjs.cloudflare.com") || lowered.Contains("cdn.jsdelivr.net"))
        {
            return false;
        }

        var pathPart = lowered.Split('?')[0];
        return pathPart.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || pathPart.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
    }

    private string NormalizeUrl(string src)
    {
        var trimmed = (src ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return $"https:{trimmed}";
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute) &&
            (absolute.Scheme == Uri.UriSchemeHttps || absolute.Scheme == Uri.UriSchemeHttp))
        {
            return absolute.AbsoluteUri;
        }

        return Uri.TryCreate(_siteBaseUri, trimmed, out var resolved)
            ? resolved.AbsoluteUri
            : $"{_siteBase}/{trimmed.TrimStart('/')}";
    }

    private static string ExtractFirstMatch(string input, Regex regex)
    {
        var match = regex.Match(input ?? string.Empty);
        return match.Success ? match.Groups[1].Value.Trim() : string.Empty;
    }

    private static string ToDisplayText(string? value, string fallback = "")
    {
        var text = HtmlEntity.DeEntitize(value?.Trim() ?? string.Empty);
        if (string.IsNullOrWhiteSpace(text))
        {
            text = fallback;
        }

        return SimplifiedChineseConverter.ToSimplified(text);
    }

    private string ExtractCoverUrl(HtmlNode? node)
    {
        if (node is null)
        {
            return string.Empty;
        }

        string rawUrl = string.Empty;
        if (node.Name.Equals("meta", StringComparison.OrdinalIgnoreCase))
        {
            rawUrl = node.GetAttributeValue("content", string.Empty);
        }
        else
        {
            foreach (var attr in new[] { "src", "data-src", "data-original", "data-lazy-src" })
            {
                var candidate = node.GetAttributeValue(attr, string.Empty);
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    rawUrl = candidate;
                    break;
                }
            }
        }

        return string.IsNullOrWhiteSpace(rawUrl) ? string.Empty : NormalizeUrl(HttpUtility.HtmlDecode(rawUrl).Trim());
    }

    private static readonly Regex LeadingIconLigatureRegex = new(
        @"^(?:thumb_up(?:_off_alt|_alt)?|thumb_down(?:_off_alt|_alt)?|favorite(?:_border|_outline)?|like)\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JsonLdDurationRegex = new(
        @"""duration""\s*:\s*""([^""]+)""|""duration""\s*:\s*(\d+(?:\.\d+)?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ExplicitDurationLabelRegex = new(
        @"(?:時長|时长|片長|片长)\s*[:：]?\s*(\d{1,2}:\d{2}(?::\d{2})?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>提取点赞按钮文本，剔除 Material Icons 图标字体（如 thumb_up）等非展示字段。</summary>
    internal static string ExtractLikesText(HtmlNode? likeNode)
    {
        if (likeNode is null)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        CollectVisibleTextExcludingIcons(likeNode, parts);
        var raw = string.Join(" ", parts.Select(part => part.Trim()).Where(part => part.Length > 0));
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = HtmlEntity.DeEntitize(likeNode.InnerText ?? string.Empty).Trim();
        }

        raw = Regex.Replace(raw, @"\s+", " ").Trim();
        raw = LeadingIconLigatureRegex.Replace(raw, string.Empty).Trim();
        return ToDisplayText(raw);
    }

    private static void CollectVisibleTextExcludingIcons(HtmlNode node, List<string> parts)
    {
        foreach (var child in node.ChildNodes)
        {
            if (child.NodeType == HtmlNodeType.Text)
            {
                var decoded = HtmlEntity.DeEntitize(child.InnerText ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(decoded))
                {
                    parts.Add(decoded);
                }
                continue;
            }

            if (child.NodeType != HtmlNodeType.Element)
            {
                continue;
            }

            if (IsIconElement(child))
            {
                continue;
            }

            CollectVisibleTextExcludingIcons(child, parts);
        }
    }

    private static bool IsIconElement(HtmlNode element)
    {
        if (element.Name.Equals("i", StringComparison.OrdinalIgnoreCase) ||
            element.Name.Equals("svg", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var classAttr = element.GetAttributeValue("class", string.Empty);
        if (string.IsNullOrWhiteSpace(classAttr))
        {
            return false;
        }

        return classAttr.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(token =>
            token.Contains("material-icons", StringComparison.OrdinalIgnoreCase) ||
            token.Contains("material-symbols", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("icon", StringComparison.OrdinalIgnoreCase) ||
            token.StartsWith("fa-", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>从播放页提取当前视频的时长（JSON-LD / meta / 当前视频卡片 / 详情文案），不误取无关推荐卡片时长。</summary>
    internal static string ExtractWatchDuration(HtmlDocument doc, string videoId, string infoText)
    {
        // 1) JSON-LD VideoObject duration（如 "PT12M34S" 或秒数）。
        foreach (var script in doc.DocumentNode.SelectNodes("//script[@type='application/ld+json']")?.ToList() ?? [])
        {
            var json = script.InnerText ?? string.Empty;
            if (string.IsNullOrWhiteSpace(json))
            {
                continue;
            }

            foreach (Match match in JsonLdDurationRegex.Matches(json))
            {
                var candidate = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                var normalized = VideoDurationProber.NormalizeDurationText(candidate);
                if (!string.IsNullOrWhiteSpace(normalized))
                {
                    return normalized;
                }
            }
        }

        // 2) <meta property="video:duration" / itemprop="duration" / name="duration">。
        foreach (var meta in doc.DocumentNode.SelectNodes(
                     "//meta[@property='video:duration' or @itemprop='duration' or @name='duration']")?.ToList() ?? [])
        {
            var normalized = VideoDurationProber.NormalizeDurationText(meta.GetAttributeValue("content", string.Empty));
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                return normalized;
            }
        }

        // 3) 播放列表/合集栏中明确指向当前 videoId 的条目时长（避免误读其他推荐视频的时长）。
        if (!string.IsNullOrWhiteSpace(videoId))
        {
            foreach (var durationNode in doc.DocumentNode.SelectNodes(
                         "//*[contains(@class, 'card-mobile-duration') or contains(@class, 'video-duration')]")?.ToList() ?? [])
            {
                var normalized = VideoDurationProber.NormalizeDurationText(HtmlEntity.DeEntitize(durationNode.InnerText ?? string.Empty));
                if (string.IsNullOrWhiteSpace(normalized))
                {
                    continue;
                }

                if (IsDurationNodeForCurrentVideo(durationNode, videoId))
                {
                    return normalized;
                }
            }
        }

        // 4) 详情文案中显式标注的时长。
        var explicitMatch = ExplicitDurationLabelRegex.Match(infoText ?? string.Empty);
        if (explicitMatch.Success)
        {
            var normalized = VideoDurationProber.NormalizeDurationText(explicitMatch.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                return normalized;
            }
        }

        return string.Empty;
    }

    private static bool IsDurationNodeForCurrentVideo(HtmlNode durationNode, string videoId)
    {
        // 向上查找所属卡片容器（最多 5 层），确认该卡片指向当前 videoId。
        var current = durationNode.ParentNode;
        for (var depth = 0; depth < 5 && current is not null; depth++, current = current.ParentNode)
        {
            if (current.Name.Equals("body", StringComparison.OrdinalIgnoreCase) ||
                current.Name.Equals("html", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (TryExtractVideoId(current, ReadLinkValue(current), out var containerId))
            {
                return string.Equals(containerId, videoId, StringComparison.OrdinalIgnoreCase);
            }

            var links = current.SelectNodes(".//a[@href or @data-href or @data-url or @data-video-id or @data-id]")?.ToList() ?? [];
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in links)
            {
                if (TryExtractVideoId(link, ReadLinkValue(link), out var id))
                {
                    ids.Add(id);
                }
            }

            if (ids.Count == 1)
            {
                return ids.Contains(videoId);
            }

            if (ids.Count > 1)
            {
                // 已越界到包含多个视频的列表容器，不再继续向上匹配。
                return false;
            }
        }

        return false;
    }

    internal static string ExtractCardDuration(HtmlNode card)
    {
        foreach (var node in card.SelectNodes(".//*[contains(@class, 'card-mobile-duration') or contains(@class, 'duration')]")?.ToList() ?? [])
        {
            var normalized = VideoDurationProber.NormalizeDurationText(HtmlEntity.DeEntitize(node.InnerText ?? string.Empty));
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                return normalized;
            }
        }

        return string.Empty;
    }

    private static int? ParseQuality(string raw)
    {
        return int.TryParse(raw.Replace("p", string.Empty, StringComparison.OrdinalIgnoreCase), out var quality)
            ? quality
            : null;
    }

    private static int? ParseQualityFromText(string raw)
    {
        var match = QualityRegex().Match(raw ?? string.Empty);
        return match.Success && int.TryParse(match.Groups[1].Value, out var quality) ? quality : null;
    }
}
