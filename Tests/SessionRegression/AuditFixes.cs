using System.Net;
using System.Net.Http;
using System.Reflection;
using Hanime1Downloader.CSharp.Models;
using Hanime1Downloader.CSharp.Services;

internal static partial class Program
{
    private static async Task CheckSessionAuditFixesAsync()
    {
        // H-15: Custom subdomain accepts parent-domain cookies while rejecting TLDs.
        var subSession = new SiteSessionContext("m.custom.invalid");
        Check(subSession.IsTrustedCookieDomain(".custom.invalid"), "custom subdomain accepts parent-domain cookie");
        Check(!subSession.IsTrustedCookieDomain(".invalid"), "custom subdomain rejects top-level domain cookie");
        Check(!SiteSessionContext.DomainMatchesHost("   ", "m.custom.invalid"), "empty-after-trim domain is rejected");

        // L-10: CloudflareDetection recognizes challenge title even when HTML is empty and builds safe context snippet.
        Check(CloudflareDetection.IsChallengePage(string.Empty, "Just a moment..."),
            "CloudflareDetection detects challenge title even with empty HTML");
        var snippet = CloudflareDetection.BuildContextSnippet("<html><title>Just a moment...</title><body>Checking</body></html>", "title=Just a moment");
        Check(snippet.Contains("Just a moment", StringComparison.OrdinalIgnoreCase),
            "CloudflareDetection.BuildContextSnippet locates synthetic title marker");

        // H-12: HasNextPage does not inflate TotalPages from previous/page=1 links on the last page.
        {
            var lastPageHtml = """
                <html><body>
                  <a href="/watch?v=999"><div class="card-mobile-title">测试视频</div></a>
                  <ul class="pagination">
                    <li><a href="/search?query=test&page=1">1</a></li>
                    <li class="active"><span>2</span></li>
                    <li class="disabled"><a rel="next" class="disabled" href="/search?query=test&page=2">Next</a></li>
                  </ul>
                </body></html>
                """;
            var b = Browser(new BrowserFetchResult { Status = 200, Html = lastPageHtml, Title = "Search" });
            using var h = new Handler(Good);
            using var http = new HttpClient(h);
            var api = new HanimeApiClient(b, http, "hanime1.me");
            var page = await api.SearchAsync("test", page: 2);
            Check(page.CurrentPage == 2 && page.TotalPages == 2,
                "search pagination on last page does not inflate TotalPages from page=1 links");
        }

        // H-13 & L-9: Traditional Chinese 觀看次數 is parsed and video source URLs are not double-HtmlDecoded.
        {
            var watchHtml = """
                <html><body>
                  <h3 id="shareBtn-title">繁體標題</h3>
                  <div class="video-description-panel">2026-01-02 觀看次數：12.3萬次</div>
                  <video id="player">
                    <source src="https://cdn.example.invalid/v.mp4?a=1&amp;amp;b=2" size="1080" type="video/mp4" />
                  </video>
                </body></html>
                """;
            var b = Browser(new BrowserFetchResult { Status = 200, Html = watchHtml, Title = "Watch" });
            using var h = new Handler(Good);
            using var http = new HttpClient(h);
            var api = new HanimeApiClient(b, http, "hanime1.me");
            var details = await api.GetDetailsAsync("777", VideoDetailsLoadOptions.Basic | VideoDetailsLoadOptions.Meta | VideoDetailsLoadOptions.Sources);
            Check(details is not null && details.Views.Contains("12.3", StringComparison.Ordinal), "Traditional Chinese 觀看次數 is parsed into Views");
            Check(details is not null && details.Sources.Count == 1 && details.Sources[0].Url == "https://cdn.example.invalid/v.mp4?a=1&amp;b=2",
                "video source URL is not double-HtmlDecoded");
        }

        {
            var routes = new List<string>();
            var browser = Browser();
            browser.PageHandler = (url, _) =>
            {
                routes.Add(url);
                var html = routes.Count == 1
                    ? "<a data-url='https://old.invalid/video.mp4'>720p</a>"
                    : """
                      <div><a data-url='https://large.invalid/video.mp4'>1080p</a>
                      <a data-url='https://other.invalid/video.mp4?x=1&amp;y=2'>720p</a></div>
                      """;
                return Task.FromResult<BrowserFetchResult?>(new BrowserFetchResult { Status = 200, Html = html });
            };
            var api = new HanimeApiClient(browser);
            const VideoDetailsLoadOptions options = VideoDetailsLoadOptions.Basic | VideoDetailsLoadOptions.Sources;
            await api.GetDetailsAsync("42", options);
            var refreshed = await api.GetDetailsAsync("42", options, forceRefresh: true);
            Check(routes.SequenceEqual(["download?v=42", "download?v=42"]) &&
                  refreshed?.Sources.SingleOrDefault(s => s.Quality == 720)?.Url == "https://other.invalid/video.mp4?x=1&y=2",
                "fresh download page keeps each button's own quality and signed URL when they share a parent");
        }

        // H-10: Caller canceling while an in-flight fetch is still pending must not leave a poisoned faulted entry behind.
        {
            var gate = new TaskCompletionSource<BrowserFetchResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callCount = 0;
            var b = Browser();
            b.RecoverySucceeds = false;
            b.NavigationResponse = Challenge(403);
            b.PageHandler = (_, _) =>
            {
                if (Interlocked.Increment(ref callCount) == 1) return gate.Task;
                return Task.FromResult<BrowserFetchResult?>(Good);
            };
            using var h = new Handler(Challenge(403));
            using var http = new HttpClient(h);
            var api = new HanimeApiClient(b, http, "hanime1.me");
            using var cts = new CancellationTokenSource();
            var fetchMethod = typeof(HanimeApiClient).GetMethod("FetchHtmlAsync", Private)!;
            var firstTask = (Task<BrowserFetchResult>)fetchMethod.Invoke(api, ["search?query=inflight", cts.Token, false])!;
            cts.Cancel();
            var threwCancel = false;
            try { await firstTask; } catch (OperationCanceledException) { threwCancel = true; }
            gate.SetResult(Challenge(403));
            await Task.Delay(50);
            var recovered = await Raw(api, "search?query=inflight");
            Check(threwCancel && callCount >= 2 && recovered.Status == 200,
                "canceled in-flight fetch that later faults is cleaned up and never poisons subsequent calls");
        }

        // Browser-session account verification: reads current logged-in identity, populates email, and detects logged-out or blocked states.
        {
            var b = Browser();
            b.PageHandler = (url, _) =>
            {
                if (url == "user/42/edit")
                    return Task.FromResult<BrowserFetchResult?>(new BrowserFetchResult
                    {
                        Status = 200,
                        Html = "<html><body><input name='email' value='tester@example.invalid' /></body></html>"
                    });
                return Task.FromResult<BrowserFetchResult?>(new BrowserFetchResult
                {
                    Status = 200,
                    Html = "<html><body><a id='user-modal-trigger' href='/user/42'><span id='user-modal-name'>Tester</span></a></body></html>"
                });
            };
            var account = new HanimeAccountService(b, "hanime1.me");
            var identity = await account.EnsureSessionAccountAsync();
            Check(identity.UserId == "42" && identity.UserName == "Tester" && identity.Email == "tester@example.invalid",
                "EnsureSessionAccountAsync resolves active browser session identity and email");

            var ambiguousBrowser = Browser();
            ambiguousBrowser.PageHandler = (_, _) => Task.FromResult<BrowserFetchResult?>(new BrowserFetchResult
            {
                Status = 200,
                Html = "<html><body>Partial page without auth header</body></html>"
            });
            var threwAmbiguousWithoutExpired = false;
            try { await new HanimeAccountService(ambiguousBrowser, "hanime1.me").EnsureSessionAccountAsync(); }
            catch (AccountSessionExpiredException) { threwAmbiguousWithoutExpired = false; }
            catch (InvalidOperationException ex) when (ex.Message.Contains("重新登录", StringComparison.Ordinal)) { threwAmbiguousWithoutExpired = true; }
            Check(threwAmbiguousWithoutExpired, "ambiguous page without /login trigger does not falsely raise AccountSessionExpiredException");

            var blockedBrowser = Browser();
            blockedBrowser.HasSessionCookies = false;
            var threwCf = false;
            try { await new HanimeAccountService(blockedBrowser, "hanime1.me").EnsureSessionAccountAsync(); }
            catch (CloudflareChallengeException) { threwCf = true; }
            Check(threwCf, "EnsureSessionAccountAsync throws CloudflareChallengeException when session cookies are missing");

            // Edge-cached guest homepage falls back to authenticated /user/{id}/edit page, preserves knownUserName, and reads email.
            var cachedHomeBrowser = Browser();
            cachedHomeBrowser.PageHandler = (url, _) =>
            {
                if (url == string.Empty)
                    return Task.FromResult<BrowserFetchResult?>(new BrowserFetchResult
                    {
                        Status = 200,
                        Url = "https://hanime1.me/",
                        Html = "<html><body><a id='user-modal-trigger' href='/login'>Login</a></body></html>"
                    });
                if (url.Equals("user/42/edit", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<BrowserFetchResult?>(new BrowserFetchResult
                    {
                        Status = 200,
                        Url = "https://hanime1.me/user/42/edit",
                        Html = "<html><body><a id='user-modal-trigger' href='/user/42'></a><input name='email' value='edit@example.invalid' /></body></html>"
                    });
                return Task.FromResult<BrowserFetchResult?>(new BrowserFetchResult { Status = 200, Html = "<html></html>" });
            };
            var verifiedViaEdit = await new HanimeAccountService(cachedHomeBrowser, "hanime1.me")
                .EnsureSessionAccountAsync(knownUserId: "42", knownUserName: "Tester");
            Check(verifiedViaEdit.UserId == "42" && verifiedViaEdit.UserName == "Tester" && verifiedViaEdit.Email == "edit@example.invalid",
                "EnsureSessionAccountAsync verifies login via /user/{id}/edit when homepage returns cached guest HTML");

            // Unauthenticated /user/{id}/edit redirecting to /login and public profile links must NEVER be falsely treated as logged in.
            var guestRedirectBrowser = Browser();
            guestRedirectBrowser.PageHandler = (url, _) =>
            {
                if (url.Equals("user/42/edit", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<BrowserFetchResult?>(new BrowserFetchResult
                    {
                        Status = 200,
                        Url = "https://hanime1.me/login",
                        Html = "<html><body><a id='user-modal-trigger' href='https://hanime1.me/login'>Login</a></body></html>"
                    });
                return Task.FromResult<BrowserFetchResult?>(new BrowserFetchResult
                {
                    Status = 200,
                    Url = "https://hanime1.me/",
                    Html = "<html><body><a id='user-modal-trigger' href='https://hanime1.me/login'>Login</a><a href='/user/42/likes?page=2'>Likes</a><a href='/user/42/playlists'>Lists</a></body></html>"
                });
            };
            var rejectedGuest = false;
            try
            {
                await new HanimeAccountService(guestRedirectBrowser, "hanime1.me")
                    .EnsureSessionAccountAsync(knownUserId: "42", knownUserName: "Tester");
            }
            catch (AccountSessionExpiredException)
            {
                rejectedGuest = true;
            }
            Check(rejectedGuest, "confirmed /login trigger raises AccountSessionExpiredException and ignores public /user/{id}/likes links");

            // SetFavoriteAsync HTTP 500 when logged out raises AccountSessionExpiredException instead of raw HTTP 500.
            var loggedOutLikeBrowser = Browser();
            loggedOutLikeBrowser.PageHandler = (_, _) => Task.FromResult<BrowserFetchResult?>(new BrowserFetchResult
            {
                Status = 200,
                Url = "https://hanime1.me/",
                Html = "<html><body><input name='_token' value='tok' /><a id='user-modal-trigger' href='https://hanime1.me/login'>Login</a></body></html>"
            });
            loggedOutLikeBrowser.PostHandler = (_, _, _, _) => Task.FromResult<BrowserFetchResult?>(new BrowserFetchResult
            {
                Status = 500,
                Url = "https://hanime1.me/like",
                Html = "Server Error"
            });
            var likePromptedRelogin = false;
            try
            {
                await new HanimeAccountService(loggedOutLikeBrowser, "hanime1.me").SetFavoriteAsync("100", true, "42");
            }
            catch (AccountSessionExpiredException)
            {
                likePromptedRelogin = true;
            }
            Check(likePromptedRelogin, "SetFavoriteAsync HTTP 500 while logged out raises AccountSessionExpiredException");
        }

        // M-4: FetchFavoriteVideosAsync raises AccountSessionExpiredException when redirected to /login instead of returning empty favorites.
        {
            var b = Browser();
            b.PageHandler = (_, _) => Task.FromResult<BrowserFetchResult?>(new BrowserFetchResult
            {
                Status = 200,
                Url = "https://hanime1.me/login",
                Html = "<html><body><form action='/login'></form></body></html>"
            });
            var account = new HanimeAccountService(b, "hanime1.me");
            var threwLoginRedirect = false;
            try
            {
                await account.FetchFavoriteVideosAsync("11");
            }
            catch (AccountSessionExpiredException)
            {
                threwLoginRedirect = true;
            }
            Check(threwLoginRedirect, "FetchFavoriteVideosAsync raises AccountSessionExpiredException on /login redirect");
        }

        // VideoLinkParser: accepts preset/alias/custom watch URLs and NEVER treats pure digits as direct video IDs.
        {
            Check(VideoLinkParser.TryExtractVideoId("https://hanime1.me/watch?v=409642", ["hanime1.com"], out var id1) && id1 == "409642",
                "VideoLinkParser parses hanime1.me watch URL even when configured site is hanime1.com");
            Check(VideoLinkParser.TryExtractVideoId("https://www.hanime1.me/watch?foo=1&v=409642&list=9#top", ["hanime1.com"], out var id2) && id2 == "409642",
                "VideoLinkParser parses www host, extra query parameters, and fragment");
            Check(VideoLinkParser.TryExtractVideoId("hanime1.me/watch?v=409642", ["hanime1.com"], out var id3) && id3 == "409642",
                "VideoLinkParser parses schemeless watch URL");
            Check(VideoLinkParser.TryExtractVideoId("https://mirror.example.invalid/watch?v=88", ["mirror.example.invalid"], out var id4) && id4 == "88",
                "VideoLinkParser parses custom configured host watch URL");
            Check(!VideoLinkParser.TryExtractVideoId("409642", ["hanime1.me", "hanime1.com"], out _),
                "VideoLinkParser treats pure numeric query as normal search rather than direct video ID");
            Check(!VideoLinkParser.TryExtractVideoId("2026", ["hanime1.me"], out _),
                "VideoLinkParser does not intercept short numeric search terms");
            Check(!VideoLinkParser.TryExtractVideoId("https://other.example.invalid/watch?v=409642", ["hanime1.me"], out _),
                "VideoLinkParser ignores unrelated external host URLs");
        }

        // Watch metadata parsing: strips Material Icons ligature (thumb_up) from Likes and extracts accurate Duration without stealing related-card duration.
        {
            var b = Browser();
            using var h = new Handler(Good);
            using var http = new HttpClient(h);
            var api = new HanimeApiClient(b, http, "hanime1.me");

            b.PageHandler = (_, _) => Task.FromResult<BrowserFetchResult?>(new BrowserFetchResult
            {
                Status = 200,
                Url = "https://hanime1.me/watch?v=409642",
                Html = """
                    <html><head>
                      <script type="application/ld+json">{"@type":"VideoObject","duration":"PT3M45S"}</script>
                    </head><body>
                      <div id="shareBtn-title">Demo Video</div>
                      <div id="video-artist-name">[Traditional] 無碼作者</div>
                      <div class="video-description-panel">2026-12-06 觀看次數：2.7萬次</div>
                      <button id="video-like-btn"><i class="material-icons">thumb_up</i><span>98% (285)</span></button>
                      <div class="related-watch-wrap"><a href="/watch?v=999999"><div class="card-mobile-duration">59:59</div><div class="home-rows-videos-title">Other</div></a></div>
                      <video id="player"><source src="https://cdn.example.invalid/v.mp4" size="720" type="video/mp4" /></video>
                    </body></html>
                    """
            });
            var details = await api.GetDetailsAsync("409642", VideoDetailsLoadOptions.Basic | VideoDetailsLoadOptions.Meta | VideoDetailsLoadOptions.RelatedVideos | VideoDetailsLoadOptions.Sources);
            Check(details is not null && details.Likes == "98% (285)" && !details.Likes.Contains("thumb_up", StringComparison.OrdinalIgnoreCase),
                "Likes parser strips Material Icons thumb_up ligature element");
            Check(details is not null && details.Duration == "03:45",
                "Watch duration parser extracts JSON-LD ISO-8601 duration instead of unrelated related-card duration");
            Check(details is not null && details.AuthorName == "[Traditional] 无码作者" &&
                  details.AuthorQueryName == "[Traditional] 無碼作者",
                "Watch parser reads the author for display while preserving the original site search term");
            Check(details is not null && details.RelatedVideos.Count == 1 && details.RelatedVideos[0].Duration == "59:59",
                "Related video summary preserves its own card duration");

            b.PageHandler = (_, _) => Task.FromResult<BrowserFetchResult?>(new BrowserFetchResult
            {
                Status = 200,
                Url = "https://hanime1.me/watch?v=409643",
                Html = "<html><body><div id='shareBtn-title'>[Fallback Studio] Prefix Artist Video</div></body></html>"
            });
            var fallbackAuthor = await api.GetDetailsAsync("409643", VideoDetailsLoadOptions.Basic);
            Check(fallbackAuthor is not null && fallbackAuthor.AuthorName == "Fallback Studio",
                "Author falls back to the existing bracket/title prefix rule when the site author header is absent");

            // Plain text thumb_up fallback and unrelated card duration rejection when JSON-LD is absent.
            var docNoDuration = new HtmlAgilityPack.HtmlDocument();
            docNoDuration.LoadHtml("""
                <html><body>
                  <button id="video-like-btn">thumb_up98%（285）</button>
                  <div class="related-watch-wrap"><a href="/watch?v=999999"><div class="card-mobile-duration">12:34</div></a></div>
                </body></html>
                """);
            var cleanedLikes = HanimeApiClient.ExtractLikesText(docNoDuration.DocumentNode.SelectSingleNode("//*[@id='video-like-btn']"));
            var noWrongDuration = HanimeApiClient.ExtractWatchDuration(docNoDuration, "409642", string.Empty);
            Check(cleanedLikes == "98%（285）", "Likes parser strips bare leading thumb_up ligature text");
            Check(string.IsNullOrEmpty(noWrongDuration), "Watch duration parser never steals an unrelated video's card-mobile-duration");

            // Current-video playlist card duration IS matched when linked to the current videoId.
            var docCurrentCard = new HtmlAgilityPack.HtmlDocument();
            docCurrentCard.LoadHtml("""
                <html><body>
                  <div class="related-watch-wrap"><a href="/watch?v=999999"><div class="card-mobile-duration">12:34</div></a></div>
                  <div class="related-watch-wrap"><a href="/watch?v=409642"><div class="card-mobile-duration">06:15</div></a></div>
                </body></html>
                """);
            Check(HanimeApiClient.ExtractWatchDuration(docCurrentCard, "409642", string.Empty) == "06:15",
                "Watch duration parser picks card-mobile-duration only for the current videoId");
        }

        // VideoDurationProber: MP4 moov/mvhd (faststart v0 + tail v1) and HLS #EXTINF sum.
        {
            static byte[] BuildMvhdV0(uint timescale, uint duration)
            {
                var box = new byte[108];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), 108);
                box[4] = (byte)'m'; box[5] = (byte)'v'; box[6] = (byte)'h'; box[7] = (byte)'d';
                box[8] = 0; // version 0
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(20, 4), timescale);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(24, 4), duration);
                return box;
            }

            static byte[] BuildMvhdV1(uint timescale, ulong duration)
            {
                var box = new byte[120];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), 120);
                box[4] = (byte)'m'; box[5] = (byte)'v'; box[6] = (byte)'h'; box[7] = (byte)'d';
                box[8] = 1; // version 1
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(28, 4), timescale);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(box.AsSpan(32, 8), duration);
                return box;
            }

            static byte[] WrapBox(string type, byte[] payload)
            {
                var box = new byte[8 + payload.Length];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
                for (var i = 0; i < 4; i++) box[4 + i] = (byte)type[i];
                payload.CopyTo(box, 8);
                return box;
            }

            var ftyp = WrapBox("ftyp", new byte[16]);
            var moovV0 = WrapBox("moov", BuildMvhdV0(1000, 225_000)); // 3m45s
            var faststartMp4 = ftyp.Concat(moovV0).ToArray();
            Check(VideoDurationProber.TryParseMp4DurationFromBytes(faststartMp4, out var s0, out _) &&
                  VideoDurationProber.FormatSeconds(s0) == "03:45",
                "VideoDurationProber parses faststart MP4 mvhd v0 duration");

            var moovV1 = WrapBox("moov", BuildMvhdV1(90_000, 90_000UL * 3725)); // 1:02:05
            var tailChunk = new byte[37].Concat(moovV1).ToArray();
            Check(VideoDurationProber.TryScanMvhdInBuffer(tailChunk, out var s1) &&
                  VideoDurationProber.FormatSeconds(s1) == "1:02:05",
                "VideoDurationProber scans unaligned tail MP4 mvhd v1 duration");

            using var hlsClient = new HttpClient(new InlineHttpHandler(req =>
            {
                var url = req.RequestUri!.AbsoluteUri;
                var body = url.EndsWith("master.m3u8", StringComparison.Ordinal)
                    ? "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000000\nindex.m3u8\n"
                    : "#EXTM3U\n#EXTINF:10.0,\ns1.ts\n#EXTINF:125.4,\ns2.ts\n#EXT-X-ENDLIST\n";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            }));
            var hlsDuration = await VideoDurationProber.ProbeDurationAsync(
                hlsClient,
                [new VideoSource { Url = "https://cdn.example.invalid/master.m3u8", Type = "application/x-mpegURL", Quality = 720 }],
                "https://hanime1.me/watch?v=409642",
                CancellationToken.None);
            Check(hlsDuration == "02:15", "VideoDurationProber resolves HLS master playlist and sums #EXTINF durations");
        }
    }

    private sealed class InlineHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
