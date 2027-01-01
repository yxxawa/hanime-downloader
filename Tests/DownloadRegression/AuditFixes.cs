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
              hlsHtml.Contains("hls.recoverMediaError()", StringComparison.Ordinal) &&
              hlsHtml.Contains("id=\"framePreview\"", StringComparison.Ordinal) &&
              hlsHtml.Contains("HLS 暂不支持预览", StringComparison.Ordinal) &&
              hlsHtml.Contains("mediaIsHls", StringComparison.Ordinal),
            "PlayerPageBuilder emits playback HLS recovery, seekApplied handshake, and buffered frame preview");

        // Signed-URL / rotated-edge MP4 resume and persisted progress reporting.
        {
            const string signedOld = "https://vdownload-3.hembed.invalid/407629-1080p.mp4?token=OLD_TOK&expires=111";
            const string signedNew = "https://vdownload-8.hembed.invalid/407629-1080p.mp4?token=NEW_TOK&expires=222";
            var signedPath = Path.Combine(Root, "signed-resume.mp4");
            using (var seedClient = Client(_ =>
            {
                var res = Response(HttpStatusCode.OK, Bytes("OLD-"), tag: "\"6a9836f2-8\"");
                res.Content.Headers.ContentLength = 8;
                return res;
            }))
            {
                await ExpectAsync<IOException>(() => Service(seedClient).DownloadAsync(signedOld, signedPath));
            }

            var persisted = DownloadService.TryReadResumeProgress(signedPath);
            Check(persisted is { BytesReceived: 4, TotalBytes: 8, Percentage: 50d, IsHls: false },
                "TryReadResumeProgress reads persisted MP4 partial progress from .tmp and .resume.tmp");

            var resumedSigned = false;
            using (var resumeClient = Client(req =>
            {
                resumedSigned = req.Headers.Range?.ToString() == "bytes=4-" &&
                                req.Headers.IfRange?.EntityTag?.Tag == "\"6a9836f2-8\"";
                var res = Partial(4, Bytes("TAIL"), 8, "\"6a9836f2-8\"");
                res.RequestMessage = req;
                return res;
            }))
            {
                await Service(resumeClient).DownloadAsync(signedNew, signedPath);
            }
            Check(resumedSigned && File.ReadAllText(signedPath) == "OLD-TAIL" && !File.Exists(signedPath + ".tmp.resume.tmp"),
                "MP4 resumes across refreshed query signature tokens and rotated CDN edge nodes when strong ETag matches");

            // Different path or different domain must NOT reuse the partial file.
            foreach (var (label, otherUrl) in new[]
            {
                ("different-path", "https://vdownload-8.hembed.invalid/999999-1080p.mp4?token=NEW"),
                ("different-domain", "https://vdownload-8.other.invalid/407629-1080p.mp4?token=NEW")
            })
            {
                var isolatedPath = Path.Combine(Root, $"no-cross-resume-{label}.mp4");
                using (var seedClient = Client(_ =>
                {
                    var res = Response(HttpStatusCode.OK, Bytes("OLD-"), tag: "\"same\"");
                    res.Content.Headers.ContentLength = 8;
                    return res;
                }))
                {
                    await ExpectAsync<IOException>(() => Service(seedClient).DownloadAsync(signedOld, isolatedPath));
                }

                var sentRange = false;
                using (var freshClient = Client(req =>
                {
                    sentRange = req.Headers.Range is not null;
                    return Response(HttpStatusCode.OK, Bytes("FRESH123"), tag: "\"same\"");
                }))
                {
                    await Service(freshClient).DownloadAsync(otherUrl, isolatedPath);
                }
                Check(!sentRange && File.ReadAllText(isolatedPath) == "FRESH123",
                    $"MP4 does not resume across {label}");
            }
        }

        // Signed-URL / rotated-edge HLS segment cache reuse & persisted progress reporting.
        {
            var seg0 = TsPackets(1, 1);
            var seg1 = TsPackets(1, 2);
            var hlsPath = Path.Combine(Root, "signed-hls.mp4");
            const string oldListUrl = "https://vdownload-3.hembed.invalid/hls/407629/index.m3u8?token=OLD";
            const string newListUrl = "https://vdownload-8.hembed.invalid/hls/407629/index.m3u8?token=NEW";

            using (var firstClient = new HttpClient(new Mock(async (req, token) =>
            {
                if (req.RequestUri!.AbsolutePath == "/hls/407629/index.m3u8")
                    return Playlist("#EXTM3U\n#EXTINF:1,\nseg0.ts?token=OLD\n#EXTINF:1,\nseg1.ts?token=OLD\n#EXT-X-ENDLIST\n", oldListUrl);
                if (req.RequestUri.AbsolutePath == "/hls/407629/seg0.ts")
                    return Response(HttpStatusCode.OK, seg0, "video/mp2t");
                // Wait until seg0 has been committed to disk so the parallel worker doesn't cancel seg0 before it finishes.
                var deadline = DateTime.UtcNow + TimeoutForTest;
                var hlsDir = hlsPath + ".hls";
                while (DateTime.UtcNow < deadline &&
                       (!Directory.Exists(hlsDir) || Directory.GetFiles(hlsDir, "segment_*_000000.bin").Length == 0))
                {
                    await Task.Delay(10, token);
                }
                return Response(HttpStatusCode.InternalServerError, []);
            })))
            {
                await ExpectAsync<HttpRequestException>(() => Service(firstClient).DownloadAsync(oldListUrl, hlsPath));
            }

            var hlsProgress = DownloadService.TryReadResumeProgress(hlsPath);
            Check(hlsProgress is { IsHls: true, CompletedSegments: 1, TotalSegments: 2, Percentage: 50d } &&
                  hlsProgress.BytesReceived == seg0.Length,
                "TryReadResumeProgress reports cached HLS segment progress from .hls/resume.json");

            var fetchedSeg0OnResume = false;
            var fetchedSeg1OnResume = false;
            using (var secondClient = Client(req =>
            {
                if (req.RequestUri!.AbsolutePath == "/hls/407629/index.m3u8")
                    return Playlist("#EXTM3U\n#EXTINF:1,\nseg0.ts?token=NEW\n#EXTINF:1,\nseg1.ts?token=NEW\n#EXT-X-ENDLIST\n", newListUrl);
                if (req.RequestUri.AbsolutePath == "/hls/407629/seg0.ts")
                {
                    fetchedSeg0OnResume = true;
                    return Response(HttpStatusCode.OK, seg0, "video/mp2t");
                }
                if (req.RequestUri.AbsolutePath == "/hls/407629/seg1.ts")
                {
                    fetchedSeg1OnResume = true;
                    return Response(HttpStatusCode.OK, seg1, "video/mp2t");
                }
                return Response(HttpStatusCode.NotFound, []);
            }))
            {
                var finalHls = await Service(secondClient).DownloadAsync(newListUrl, hlsPath);
                Check(!fetchedSeg0OnResume && fetchedSeg1OnResume &&
                      File.ReadAllBytes(finalHls).SequenceEqual(seg0.Concat(seg1)),
                    "HLS reuses already downloaded segments across refreshed query tokens and rotated CDN edge nodes");
            }
        }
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

            var postVerifyResolveStarted = Signal();
            var releasePostVerifyResolve = Signal();
            core.AddWebResourceRequestedFilter($"https://{host}/*", Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += async (_, e) =>
            {
                var uri = new Uri(e.Request.Uri);
                if (uri.Host != host) throw new InvalidOperationException("Unexpected external browser request.");
                var query = uri.Query;
                var vIdx = query.IndexOf("v=", StringComparison.OrdinalIgnoreCase);
                var requestedId = vIdx >= 0 ? query[(vIdx + 2)..] : string.Empty;
                if (requestedId.Length > 0) requestedWatchIds.Add(requestedId);
                if (!browser.IsVisible && requestedId == "101" && !postVerifyResolveStarted.Task.IsCompleted)
                {
                    var deferral = e.GetDeferral();
                    try
                    {
                        postVerifyResolveStarted.TrySetResult();
                        await releasePostVerifyResolve.Task.WaitAsync(TimeoutForTest);
                    }
                    finally
                    {
                        var heldHtml = "<html><head><title>Video</title></head><body><h3 id='shareBtn-title'>Test Video</h3><video id='player'><source src='https://media.example.invalid/v1-720.mp4' size='720' type='video/mp4'/></video></body></html>";
                        e.Response = core.Environment.CreateWebResourceResponse(
                            new MemoryStream(Encoding.UTF8.GetBytes(heldHtml)),
                            200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\n");
                        deferral.Complete();
                    }
                    return;
                }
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

            // Complete verification and hold v1's post-verification watch fetch so we deterministically verify v2/v3 never preload.
            var cookie = core.CookieManager.CreateCookie("cf_clearance", "synthetic-restart-ok", host, "/");
            cookie.Expires = DateTime.UtcNow.AddMinutes(10);
            cookie.IsSecure = true;
            core.CookieManager.AddOrUpdateCookie(cookie);
            startup.TrySetResult("done");

            await UntilAsync(() => !browser.IsVisible);
            await postVerifyResolveStarted.Task.WaitAsync(TimeoutForTest);
            await Task.Delay(200);
            var requestedDistinct = requestedWatchIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            Check(requestedDistinct.Contains("101") && !requestedDistinct.Contains("102") && !requestedDistinct.Contains("103") &&
                  Get(v2, "IsDownloading") is false && Get(v2, "ShowProgress") is false &&
                  Get(v3, "IsDownloading") is false && Get(v3, "ShowProgress") is false,
                "after verification completes, only the active downloading item loads while remaining queued items stay waiting");

            Call(window, "RequestQueuePause");
            releasePostVerifyResolve.TrySetResult();
            await run.WaitAsync(TimeoutForTest);
        }
        finally
        {
            startup.TrySetResult("done");
            releaseFirstDownload.TrySetResult();
            Call(window, "RequestQueuePause");
            SetField(window, "_isDownloadingQueue", false);
            browser.ForceClose();
            window.Close();
        }

        // 2. Restarted app restores persisted progress from .tmp + .resume.tmp on LoadDownloadQueue.
        {
            using var unusedHttp2 = Client(_ => throw new InvalidOperationException("Unexpected network request."));
            var restoreWindow = Setup(unusedHttp2, 1, "restart-progress-restore");
            try
            {
                var dlDir = Path.Combine(Root, "restart-progress-restore");
                Directory.CreateDirectory(dlDir);
                var partialTarget = Path.Combine(dlDir, "partial.mp4");
                var waitingTarget = Path.Combine(dlDir, "waiting.mp4");
                await File.WriteAllBytesAsync(partialTarget + ".tmp", Bytes("HALF"));
                await File.WriteAllTextAsync(partialTarget + ".tmp.resume.tmp", System.Text.Json.JsonSerializer.Serialize(new
                {
                    RequestUrl = "https://vdownload-3.hembed.invalid/407629-1080p.mp4?token=OLD",
                    ResponseUrl = "https://vdownload-3.hembed.invalid/407629-1080p.mp4?token=OLD",
                    EntityTag = "\"etag-1\"",
                    TotalBytes = 8L
                }));
                await File.WriteAllTextAsync(AppPaths.DownloadQueueFile, System.Text.Json.JsonSerializer.Serialize(new[]
                {
                    new { Title = "Partial Video", Url = "https://vdownload-3.hembed.invalid/407629-1080p.mp4?token=OLD", Type = "video/mp4", Quality = 1080, VideoId = "407629", TargetPath = partialTarget, HasError = false },
                    new { Title = "Waiting Video", Url = "https://vdownload-3.hembed.invalid/407630-1080p.mp4?token=OLD", Type = "video/mp4", Quality = 1080, VideoId = "407630", TargetPath = waitingTarget, HasError = false }
                }));

                Call(restoreWindow, "LoadDownloadQueue");
                var queue = ((System.Collections.IList)Field(restoreWindow, "_downloadQueue")!).Cast<object>().ToList();
                Check(queue.Count == 2 &&
                      Get(queue[0], "QueueState")?.ToString() == "Paused" &&
                      Get(queue[0], "StageText")?.ToString() == "暂停" &&
                      Get(queue[0], "ShowProgress") is true &&
                      Get(queue[0], "ProgressValue") is double restoredPct && Math.Abs(restoredPct - 50d) < 0.01 &&
                      (Get(queue[0], "QueueStatusText")?.ToString()?.Contains("50.0%", StringComparison.Ordinal) ?? false) &&
                      Get(queue[1], "QueueState")?.ToString() == "Waiting" &&
                      Get(queue[1], "ShowProgress") is false &&
                      Field(restoreWindow, "_hasPausedQueue") is true,
                    "LoadDownloadQueue restores persisted partial progress bar and paused state on restart");
            }
            finally
            {
                try { File.Delete(AppPaths.DownloadQueueFile); } catch { }
                restoreWindow.Close();
            }
        }

        // 3. BindAccountInBrowserAsync opens built-in browser login, auto-detects login completion, and preserves cf_clearance when switching accounts.
        {
            const string bindHost = "bind-verify.example.invalid";
            using var unusedHttp3 = Client(_ => throw new InvalidOperationException("Unexpected direct HTTP request during account bind."));
            var bindWindow = Setup(unusedHttp3, 1, "bind-verify");
            var bindSettings = (AppSettings)Field(bindWindow, "_settings")!;
            bindSettings.SiteHost = bindHost;
            var bindBrowser = new CloudflareWindow(bindHost);
            SetField(bindWindow, "_cloudflareWindow", bindBrowser);
            try
            {
                await ((Task)typeof(CloudflareWindow).GetMethod("EnsureInitializedAsync", PrivateInstance)!.Invoke(bindBrowser, null)!).WaitAsync(TimeoutForTest);
                var webView = (Microsoft.Web.WebView2.Wpf.WebView2)bindBrowser.FindName("Browser");
                var core = webView.CoreWebView2!;
                foreach (var existing in await core.CookieManager.GetCookiesAsync(string.Empty))
                {
                    if (existing.Domain.Contains(bindHost, StringComparison.OrdinalIgnoreCase))
                        core.CookieManager.DeleteCookie(existing);
                }
                // Flush async DeleteCookie IPC before seeding fresh test cookies.
                _ = await core.CookieManager.GetCookiesAsync(string.Empty);

                // Seed cf_clearance and an old auth cookie to verify switchAccount=true clears only auth cookies.
                var cfCookie = core.CookieManager.CreateCookie("cf_clearance", "synthetic-bind-ok", bindHost, "/");
                cfCookie.Expires = DateTime.UtcNow.AddMinutes(10);
                cfCookie.IsSecure = true;
                core.CookieManager.AddOrUpdateCookie(cfCookie);
                var oldSessionCookie = core.CookieManager.CreateCookie("hanime1_session", "old-session", bindHost, "/");
                oldSessionCookie.Expires = DateTime.UtcNow.AddMinutes(10);
                oldSessionCookie.IsSecure = true;
                core.CookieManager.AddOrUpdateCookie(oldSessionCookie);
                // Flush async AddOrUpdateCookie IPC before ClearAuthCookiesKeepClearanceAsync enumerates cookies.
                _ = await core.CookieManager.GetCookiesAsync($"https://{bindHost}/");

                var loginPageLoaded = Signal();
                var loggedIn = false;
                core.AddWebResourceRequestedFilter($"https://{bindHost}/*", Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += (_, e) =>
                {
                    var uri = new Uri(e.Request.Uri);
                    if (uri.Host != bindHost) throw new InvalidOperationException("Unexpected external browser request.");
                    string html;
                    if (uri.AbsolutePath.Equals("/login", StringComparison.OrdinalIgnoreCase))
                    {
                        loginPageLoaded.TrySetResult();
                        html = "<html><head><title>Login</title></head><body><form><input name='_token' value='bind-tok-1' /></form></body></html>";
                    }
                    else if (uri.AbsolutePath.Equals("/user/77/edit", StringComparison.OrdinalIgnoreCase))
                    {
                        html = "<html><head><title>Edit</title></head><body><input name='email' value='bound@example.invalid' /></body></html>";
                    }
                    else
                    {
                        html = loggedIn
                            ? "<html><head><title>Home</title></head><body><a id='user-modal-trigger' href='/user/77'><span id='user-modal-name'>BoundUser</span></a></body></html>"
                            : "<html><head><title>Home</title></head><body><p>Guest</p></body></html>";
                    }

                    e.Response = core.Environment.CreateWebResourceResponse(
                        new MemoryStream(Encoding.UTF8.GetBytes(html)),
                        200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\n");
                };

                var bindTask = (Task<HanimeAccountIdentity?>)Call(bindWindow, "BindAccountInBrowserAsync", true, CancellationToken.None)!;
                await UntilAsync(() => bindBrowser.IsVisible);
                await loginPageLoaded.Task.WaitAsync(TimeoutForTest);
                var remainingCookies = await core.CookieManager.GetCookiesAsync($"https://{bindHost}/");
                var finishButton = (System.Windows.Controls.Button)bindBrowser.FindName("FinishButton");
                var hasCf = remainingCookies.Any(c => c.Name == "cf_clearance");
                var hasOld = remainingCookies.Any(c => c.Name == "hanime1_session");
                Check(bindBrowser.IsVisible &&
                      bindBrowser.Title == "账号登录与绑定" &&
                      Equals(finishButton.Content, "登录完成") &&
                      !bindTask.IsCompleted &&
                      hasCf &&
                      !hasOld,
                    "BindAccountInBrowserAsync opens login browser, keeps cf_clearance while clearing old auth cookies, and waits on /login");

                // Simulate user completing human verification and logging in -> site redirects to authenticated homepage.
                loggedIn = true;
                core.Navigate($"https://{bindHost}/");

                var identity = await bindTask.WaitAsync(TimeoutForTest);
                Check(identity is { UserId: "77", UserName: "BoundUser", Email: "bound@example.invalid" } &&
                      !bindBrowser.IsVisible &&
                      bindBrowser.Title == "Cloudflare 验证" &&
                      Equals(finishButton.Content, "验证完成"),
                    "BindAccountInBrowserAsync auto-detects logged-in account, hides browser, restores window labels, and reads email");
            }
            finally
            {
                bindBrowser.ForceClose();
                bindWindow.Close();
            }
        }

        // Account favorites disk cache path isolates per (siteHost, userId) and stays separate from local favorites.json.
        {
            var cacheA = AppPaths.AccountFavoritesCacheFile("hanime1.com", "2167750");
            var cacheB = AppPaths.AccountFavoritesCacheFile("hanime1.me", "2167750");
            var cacheOtherUser = AppPaths.AccountFavoritesCacheFile("hanime1.com", "99999");
            var cacheMissingUser = AppPaths.AccountFavoritesCacheFile("hanime1.com", "   ");
            Check(!string.IsNullOrWhiteSpace(cacheA) &&
                  !string.Equals(cacheA, AppPaths.FavoritesFile, StringComparison.OrdinalIgnoreCase) &&
                  !string.Equals(cacheA, cacheB, StringComparison.OrdinalIgnoreCase) &&
                  !string.Equals(cacheA, cacheOtherUser, StringComparison.OrdinalIgnoreCase) &&
                  cacheMissingUser is null,
                "AppPaths.AccountFavoritesCacheFile isolates synced account favorites per site and user separately from local favorites.json");
        }
    }

    private sealed class FuncHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
