using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using Hanime1Downloader.CSharp.Models;
using Hanime1Downloader.CSharp.Services;
using Hanime1Downloader.CSharp.Views;

internal static partial class Program
{
    private static async Task CheckAuditFixesAsync()
    {
        // C-1: M3U8 #EXT-X-BYTERANGE omitted first @offset advances correctly and rejects invalid/negative @offset.
        var playlist = M3u8PlaylistParser.Parse(
            """
            #EXTM3U
            #EXT-X-VERSION:4
            #EXT-X-TARGETDURATION:10
            #EXT-X-BYTERANGE:100
            seg.ts
            #EXT-X-BYTERANGE:200
            seg.ts
            #EXT-X-BYTERANGE:50
            seg.ts
            #EXT-X-ENDLIST
            """,
            new Uri(Host + "br/index.m3u8"));
        Check(playlist.Segments.Count == 3 &&
              playlist.Segments[0].ByteRange?.Offset == 0 && playlist.Segments[0].ByteRange?.Length == 100 &&
              playlist.Segments[1].ByteRange?.Offset == 100 && playlist.Segments[1].ByteRange?.Length == 200 &&
              playlist.Segments[2].ByteRange?.Offset == 300 && playlist.Segments[2].ByteRange?.Length == 50,
            "M3U8 omitted first BYTERANGE offset starts at 0 and advances sequentially");

        var badOffsetThrew = false;
        try
        {
            M3u8PlaylistParser.Parse(
                "#EXTM3U\n#EXT-X-BYTERANGE:100@-5\nseg.ts\n#EXT-X-ENDLIST",
                new Uri(Host + "br/bad.m3u8"));
        }
        catch (InvalidDataException) { badOffsetThrew = true; }
        Check(badOffsetThrew, "M3U8 negative BYTERANGE offset throws InvalidDataException");

        // M-13: Unresolvable segment URI throws instead of silently shifting sequence numbers.
        var badUriThrew = false;
        try
        {
            M3u8PlaylistParser.Parse(
                "#EXTM3U\n#EXTINF:5,\nhttp://[invalid-host\n#EXT-X-ENDLIST",
                new Uri(Host + "br/baduri.m3u8"));
        }
        catch (InvalidDataException) { badUriThrew = true; }
        Check(badUriThrew, "M3U8 unresolvable segment URI throws InvalidDataException");

        // M-1: SSRF host validation blocks IPv4-mapped IPv6, trailing-dot localhost, and unspecified addresses.
        foreach (var blockedUrl in new[]
        {
            "http://[::ffff:127.0.0.1]/secret",
            "http://[::ffff:10.0.0.1]/secret",
            "http://localhost./secret",
            "http://0.0.0.0/secret",
            "http://[::]/secret",
            "https://169.254.169.254/latest/meta-data/"
        })
        {
            var rejected = false;
            try { DownloadService.ValidateHttpUrl(blockedUrl); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, "SSRF host validation rejects " + blockedUrl);
        }

        // M-1: SafeRedirectHandler rejects 302 redirect to loopback before sending second request.
        {
            var innerHandlerType = typeof(HanimeHttpClientFactory).GetNestedType("SafeRedirectHandler", PrivateStatic | BindingFlags.NonPublic)!;
            var stubHits = 0;
            using var stub = new FuncHandler(req =>
            {
                stubHits++;
                var res = new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = req };
                res.Headers.Location = new Uri("http://127.0.0.1/internal");
                return res;
            });
            using var safeHandler = (HttpMessageHandler)Activator.CreateInstance(innerHandlerType, stub)!;
            using var redirectClient = new HttpClient(safeHandler);
            var ex = await ExpectAsync<ArgumentException>(() => redirectClient.GetAsync(Host + "redir"));
            Check(stubHits == 1 && ex is not null, "SafeRedirectHandler blocks 302 redirect to loopback before requesting target");
        }

        // M-10: DownloadPathGuard sanitizes reserved device names after truncation and with multiple dots.
        var paddedReserved = "CON" + new string(' ', 185) + "x";
        var sanitizedPadded = DownloadPathGuard.SanitizeFileName(paddedReserved);
        Check(!string.Equals(sanitizedPadded, "CON", StringComparison.OrdinalIgnoreCase) && sanitizedPadded.StartsWith("_CON", StringComparison.OrdinalIgnoreCase),
            "truncating whitespace-padded reserved Windows name still sanitizes CON");
        var multiDotReserved = DownloadPathGuard.SanitizeFileName("CON.part1.mp4");
        Check(multiDotReserved.StartsWith("_CON", StringComparison.OrdinalIgnoreCase),
            "multi-dot Windows reserved device name CON.part1.mp4 is sanitized");

        // L-5: ProbeAsync on 206 bytes 0-0/* returns ContentLength == null instead of 1.
        {
            using var client = Client(req =>
            {
                var res = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent([0x00]),
                    RequestMessage = req
                };
                res.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
                res.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-0/*");
                return res;
            });
            var probe = await Service(client).ProbeAsync(Video);
            Check(probe.ContentLength is null && probe.IsPartial, "ProbeAsync treats 206 bytes 0-0/* as unknown ContentLength");
        }

        // M-11: Server-capped 206 Partial Content continuation completes without burning retries.
        {
            var fullData = Encoding.ASCII.GetBytes("0123456789ABCDEF");
            var requestCount = 0;
            using var client = Client(req =>
            {
                requestCount++;
                var start = (int)(req.Headers.Range?.Ranges.FirstOrDefault()?.From ?? 0);
                var len = Math.Min(6, fullData.Length - start);
                var slice = fullData[start..(start + len)];
                return Partial(start, slice, fullData.Length);
            });
            var outPath = Path.Combine(Root, "chunked-206.mp4");
            await Service(client).DownloadAsync(Video, outPath, mediaType: "mp4");
            Check(requestCount == 3 && File.ReadAllBytes(outPath).SequenceEqual(fullData),
                "server-capped 206 responses continue across ranges without failing or retrying");
        }

        // M-12: Circular master M3U8 playlist fails fast with InvalidDataException instead of looping forever.
        {
            using var client = Client(req => req.RequestUri!.AbsolutePath switch
            {
                "/loop/a.m3u8" => Playlist("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000\nb.m3u8\n", Host + "loop/a.m3u8"),
                "/loop/b.m3u8" => Playlist("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000\na.m3u8\n", Host + "loop/b.m3u8"),
                _ => Response(HttpStatusCode.NotFound, [])
            });
            var outPath = Path.Combine(Root, "loop.mp4");
            await ExpectAsync<InvalidDataException>(() =>
                Service(client).DownloadAsync(Host + "loop/a.m3u8", outPath, mediaType: "hls"));
            Check(true, "circular master M3U8 playlist throws InvalidDataException");
        }

        // H-3: AES-128 key returning 200 HTML is rejected and does NOT poison _keyCache on subsequent valid fetch.
        {
            var keyCalls = 0;
            var key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
            var iv = new byte[16];
            var plain = new byte[188];
            plain[0] = 0x47;
            byte[] cipher;
            using (var aes = System.Security.Cryptography.Aes.Create())
            {
                aes.Key = key; aes.IV = iv;
                cipher = aes.CreateEncryptor().TransformFinalBlock(plain, 0, plain.Length);
            }
            using var client = Client(req => req.RequestUri!.AbsolutePath switch
            {
                "/keytest/index.m3u8" => Playlist(
                    "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\",IV=0x00000000000000000000000000000000\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n",
                    Host + "keytest/index.m3u8"),
                "/keytest/key.bin" => ++keyCalls switch
                {
                    1 => Response(HttpStatusCode.OK, Encoding.UTF8.GetBytes("<html>Cloudflare challenge</html>"), "text/html"),
                    2 => Response(HttpStatusCode.OK, new byte[32], "application/octet-stream"),
                    _ => Response(HttpStatusCode.OK, key, "application/octet-stream")
                },
                "/keytest/seg.ts" => Response(HttpStatusCode.OK, cipher, "video/mp2t"),
                _ => Response(HttpStatusCode.NotFound, [])
            });
            var svc = Service(client);
            var out1 = Path.Combine(Root, "keytest1.mp4");
            await ExpectAsync<InvalidOperationException>(() => svc.DownloadAsync(Host + "keytest/index.m3u8", out1, mediaType: "hls"));
            var out2 = Path.Combine(Root, "keytest2.mp4");
            await ExpectAsync<InvalidDataException>(() => svc.DownloadAsync(Host + "keytest/index.m3u8", out2, mediaType: "hls"));
            var out3 = Path.Combine(Root, "keytest3.mp4");
            var actual = await svc.DownloadAsync(Host + "keytest/index.m3u8", out3, mediaType: "hls");
            Check(keyCalls == 3 && File.ReadAllBytes(actual).SequenceEqual(plain),
                "HTML and wrong-length AES-128 key responses are rejected without poisoning the key cache");
        }

        // H-1 & L-10: UpdateChecker URL trust & safe HTTP URL validation.
        Check(UpdateChecker.IsTrustedReleaseUrl("https://github.com/yxxawa/hanime-downloader/releases/tag/5.1.4"),
            "trusted canonical GitHub release URL is accepted");
        Check(UpdateChecker.IsTrustedReleaseUrl("https://github.com/yxxawa/hanime1-downloader/releases/tag/v5.1.4"),
            "trusted legacy GitHub release URL is accepted");
        foreach (var badRelease in new[]
        {
            "https://evil.invalid/yxxawa/hanime1-downloader/releases/tag/v9.9.9",
            "https://github.com/other/repo/releases/tag/v1.0.0",
            "https://user@github.com/yxxawa/hanime1-downloader/releases/tag/v1.0.0",
            "https://github.com:8443/yxxawa/hanime1-downloader/releases/tag/v1.0.0",
            "file:///C:/Windows/System32/calc.exe",
            "javascript:alert(1)"
        })
        {
            Check(!UpdateChecker.IsTrustedReleaseUrl(badRelease), "untrusted release URL rejected: " + badRelease);
        }
        Check(UpdateChecker.IsSafeHttpUrl("https://hanime1.me/watch?v=12345") &&
              !UpdateChecker.IsSafeHttpUrl("file:///C:/test.txt") &&
              !UpdateChecker.IsSafeHttpUrl("javascript:alert(1)"),
            "IsSafeHttpUrl permits http/https and rejects non-HTTP schemes");

        // L-11: BrowserIdentity handles dot-only version without throwing.
        var ua = BrowserIdentity.BuildUserAgent("...");
        Check(ua.Contains("Chrome/"), "BrowserIdentity handles dot-only version string safely");

        // L-1 & H-16: PlayerPageBuilder includes error banner, seekApplied flag, and bounded HLS recovery.
        var hlsHtml = PlayerPageBuilder.Build("Test", "https://example.invalid/a.m3u8", "application/x-mpegURL", restoredPosition: 20, restoredVolume: 0.7);
        Check(hlsHtml.Contains("id=\"errorBanner\"", StringComparison.Ordinal) &&
              hlsHtml.Contains("__hanimeSeekApplied", StringComparison.Ordinal) &&
              hlsHtml.Contains("hls.startLoad()", StringComparison.Ordinal) &&
              hlsHtml.Contains("hls.recoverMediaError()", StringComparison.Ordinal),
            "PlayerPageBuilder emits visible error banner, seekApplied handshake, and HLS recovery");
    }

    private static async Task CheckPostRestartQueueVerificationAndConcurrencyAsync()
    {
        // 1. Restarted app with _apiClient == null, no valid cookies, and 3 failed items retried at once:
        //    - immediately opens verification popup instead of failing as "无可用链接";
        //    - respects MaxConcurrentDownloads = 1 even when all 3 items are in _reResolveItems (no all-blue storm);
        //    - after verification completes, ONLY loads the active downloading item (never refreshes the whole queue).
        const string host = "restart-queue.example.invalid";
        var startup = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDownloadStarted = Signal();
        var releaseFirstDownload = Signal();
        var requestedWatchIds = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var unusedHttp = Client(_ => throw new InvalidOperationException("Unexpected direct HTTP request."));
        var window = Setup(unusedHttp, 1, "restart-verify");
        var settings = (AppSettings)Field(window, "_settings")!;
        settings.SiteHost = host;
        var browser = new CloudflareWindow(host);
        SetField(window, "_cloudflareWindow", browser);
        SetField(window, "_apiClient", null!);
        SetField(window, "_downloadService", null!);
        SetField(window, "_startupSessionTask", startup.Task);

        try
        {
            await ((Task)typeof(CloudflareWindow).GetMethod("EnsureInitializedAsync", PrivateInstance)!.Invoke(browser, null)!).WaitAsync(TimeoutForTest);
            var webView = (Microsoft.Web.WebView2.Wpf.WebView2)browser.FindName("Browser");
            var core = webView.CoreWebView2!;
            foreach (var existing in await core.CookieManager.GetCookiesAsync(string.Empty))
            {
                if (existing.Domain.Contains(host, StringComparison.OrdinalIgnoreCase))
                    core.CookieManager.DeleteCookie(existing);
            }

            core.AddWebResourceRequestedFilter($"https://{host}/*", Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                var uri = new Uri(e.Request.Uri);
                if (uri.Host != host) throw new InvalidOperationException("Unexpected external browser request.");
                var query = uri.Query;
                var vIdx = query.IndexOf("v=", StringComparison.OrdinalIgnoreCase);
                if (vIdx >= 0) requestedWatchIds.Add(query[(vIdx + 2)..]);
                var html = "<html><head><title>Video</title></head><body><h3 id='shareBtn-title'>Test Video</h3><video id='player'><source src='https://media.example.invalid/v1-720.mp4' size='720' type='video/mp4'/></video></body></html>";
                e.Response = core.Environment.CreateWebResourceResponse(
                    new MemoryStream(Encoding.UTF8.GetBytes(html)),
                    200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\n");
            };

            var v1 = Enqueue(window, "101", Source("101"));
            var v2 = Enqueue(window, "102", Source("102"));
            var v3 = Enqueue(window, "103", Source("103"));
            ((System.Collections.IDictionary)Field(window, "_videoDetailsCache")!).Clear();
            // Simulate all 3 items failed & retried together (previously bypassed concurrency limit and turned all 3 blue).
            foreach (var item in new[] { v1, v2, v3 })
            {
                Put(item, "HasError", true);
                Put(item, "QueueState", Enum.Parse(item.GetType().GetProperty("QueueState")!.PropertyType, "Error"));
            }
            var failedList = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(v1.GetType()))!;
            failedList.Add(v1); failedList.Add(v2); failedList.Add(v3);

            var run = (Task)Call(window, "ReResolveQueueItemsAsync", failedList)!;
            await UntilAsync(() => browser.IsVisible);
            Check(browser.IsVisible &&
                  Get(v1, "IsDownloading") is true &&
                  Get(v2, "IsDownloading") is false && Get(v2, "ShowProgress") is false &&
                  Get(v3, "IsDownloading") is false && Get(v3, "ShowProgress") is false,
                "starting/retrying queue after restart with uninitialized session opens verification popup immediately for active item only");

            // Complete verification and gate v1 media download so we can verify v2/v3 are never preloaded.
            var cookie = core.CookieManager.CreateCookie("cf_clearance", "synthetic-restart-ok", host, "/");
            cookie.Expires = DateTime.UtcNow.AddMinutes(10);
            cookie.IsSecure = true;
            core.CookieManager.AddOrUpdateCookie(cookie);
            startup.TrySetResult("done");

            await UntilAsync(() => !browser.IsVisible);
            using var mediaClient = new HttpClient(new Mock(async (request, token) =>
            {
                if (request.Headers.Range is not null) return Partial(0, [1], 4);
                firstDownloadStarted.TrySetResult();
                await releaseFirstDownload.Task.WaitAsync(token);
                return Response(HttpStatusCode.OK, Bytes("VID1"));
            }));
            SetField(window, "_downloadService", Service(mediaClient));

            await Task.Delay(300);
            var requestedDistinct = requestedWatchIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            Check(requestedDistinct.Contains("101") && !requestedDistinct.Contains("102") && !requestedDistinct.Contains("103") &&
                  Get(v2, "IsDownloading") is false && Get(v2, "ShowProgress") is false &&
                  Get(v3, "IsDownloading") is false && Get(v3, "ShowProgress") is false,
                "after verification completes, only the active downloading item loads while remaining queued items stay waiting");

            Call(window, "RequestQueuePause");
            releaseFirstDownload.TrySetResult();
            await run.WaitAsync(TimeoutForTest);
        }
        finally
        {
            startup.TrySetResult("done");
            releaseFirstDownload.TrySetResult();
            browser.ForceClose();
            window.Close();
        }
    }

    private sealed class FuncHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
