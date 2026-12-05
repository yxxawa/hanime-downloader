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

        // C-3: Explicit password login rejects mismatched account instead of silently binding previous user.
        {
            var b = Browser();
            var loggedInHome = new BrowserFetchResult
            {
                Status = 200,
                Html = "<html><body><a id='user-modal-trigger' href='/user/11'><span id='user-modal-name'>OldUser</span></a><input name='_token' value='tok1' /></body></html>"
            };
            var editAccountA = new BrowserFetchResult
            {
                Status = 200,
                Html = "<html><body><input name='email' value='old@example.invalid' /></body></html>"
            };
            var loginPage = new BrowserFetchResult
            {
                Status = 200,
                Html = "<html><body><input name='_token' value='tok2' /></body></html>"
            };
            var step = 0;
            b.PageHandler = (url, _) =>
            {
                if (url == "login") return Task.FromResult<BrowserFetchResult?>(loginPage);
                if (url.StartsWith("user/11/edit", StringComparison.OrdinalIgnoreCase)) return Task.FromResult<BrowserFetchResult?>(editAccountA);
                if (url == string.Empty)
                {
                    step++;
                    return Task.FromResult<BrowserFetchResult?>(step == 1
                        ? new BrowserFetchResult { Status = 200, Html = "<html><body>Guest</body></html>" }
                        : loggedInHome);
                }
                return Task.FromResult<BrowserFetchResult?>(loggedInHome);
            };
            b.DirectPostHandler = (_, _, _, _) => Task.FromResult<BrowserFetchResult?>(loggedInHome);
            var account = new HanimeAccountService(b, "hanime1.me");
            var rejectedMismatch = false;
            try
            {
                await account.EnsureLoggedInAsync("new@example.invalid", "wrong-password");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("不一致", StringComparison.Ordinal))
            {
                rejectedMismatch = true;
            }
            Check(rejectedMismatch, "explicit password login rejects mismatched actual account email");
        }

        // M-4: FetchFavoriteVideosAsync throws when redirected to /login instead of returning empty favorites.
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
            catch (InvalidOperationException)
            {
                threwLoginRedirect = true;
            }
            Check(threwLoginRedirect, "FetchFavoriteVideosAsync throws on /login redirect instead of clearing favorites");
        }
    }
}
