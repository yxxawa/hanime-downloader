using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using Hanime1Downloader.CSharp.Models;
using Hanime1Downloader.CSharp.Services;

internal static partial class Program
{
    // Let HttpClient and SslStream generate the actual exception chain without making a network connection.
    private sealed class ResetDuringHandshake : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("Connection reset", new SocketException((int)SocketError.ConnectionReset)));
    }

    private static DownloadService RetryingService(HttpClient client, int attempts = 2) =>
        new(client, retryPolicy: new DownloadRetryPolicy(attempts, TimeSpan.Zero));

    private static HttpRequestException TlsReset() =>
        new(HttpRequestError.SecureConnectionError, "TLS handshake failed",
            new IOException("Connection reset", new SocketException((int)SocketError.ConnectionReset)));

    private static async Task CheckTlsRetriesAsync()
    {
        var connections = 0;
        using (var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = (_, _) =>
            {
                connections++;
                return ValueTask.FromResult<Stream>(new ResetDuringHandshake());
            }
        }) { DefaultRequestVersion = HttpVersion.Version20 })
        {
            var ex = await ExpectAsync<HttpRequestException>(() => RetryingService(client).ProbeAsync(Video));
            Check(DownloadRetryPolicy.IsTlsConnectionReset(ex) && connections == 1,
                "real SslStream reset is identified and the optional probe does not spend a second retry budget");
        }

        var path = Path.Combine(Root, "tls-resume.mp4");
        await SeedInterruptedDownloadAsync(path);
        var versions = new List<Version>();
        using (var client = Client(request =>
        {
            versions.Add(request.Version);
            if (versions.Count == 1) throw TlsReset();
            if (request.Headers.Range?.ToString() != "bytes=4-" || request.Headers.IfRange?.EntityTag?.Tag != "\"old\"")
                throw new InvalidOperationException("Lost Range or If-Range on TLS retry.");
            return Partial(4, Bytes("TAIL"), 8, "\"old\"");
        }))
        {
            client.DefaultRequestVersion = HttpVersion.Version20;
            await RetryingService(client).DownloadAsync(Video, path);
            Check(versions.SequenceEqual([HttpVersion.Version20, HttpVersion.Version11]) &&
                  File.ReadAllText(path) == "OLD-TAIL" && client.DefaultRequestVersion == HttpVersion.Version20,
                "same-host TLS retry can negotiate HTTP/1.1 locally without losing validated MP4 progress");
        }

        var lookups = 0;
        Task<Uri?> Resolve(CancellationToken _) { lookups++; return Task.FromResult<Uri?>(null); }
        versions.Clear();
        var segment = new byte[188];
        segment[0] = 0x47;
        using (var client = Client(request =>
        {
            versions.Add(request.Version);
            if (request.Version == HttpVersion.Version20) throw TlsReset();
            return request.RequestUri!.AbsolutePath.EndsWith(".m3u8", StringComparison.Ordinal)
                ? Playlist("#EXTM3U\n#EXTINF:1,\none.ts\n#EXT-X-ENDLIST\n", Host + "reset.m3u8")
                : Response(HttpStatusCode.OK, segment, "video/mp2t");
        }))
        {
            client.DefaultRequestVersion = HttpVersion.Version20;
            var result = await RetryingService(client).DownloadAsync(Host + "reset.m3u8",
                Path.Combine(Root, "tls-hls.mp4"), resolveAlternateMp4: Resolve);
            Check(versions.SequenceEqual([HttpVersion.Version20, HttpVersion.Version11, HttpVersion.Version20, HttpVersion.Version11]) &&
                  lookups == 0 && File.ReadAllBytes(result).SequenceEqual(segment),
                "HLS playlist and segment independently recover from TLS resets without invoking the MP4 resolver");
        }

        versions.Clear();
        using (var client = Client(request =>
        {
            versions.Add(request.Version);
            throw TlsReset();
        }))
        {
            client.DefaultRequestVersion = HttpVersion.Version20;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
            var target = Path.Combine(Root, "tls-failure.mp4");
            await ExpectAsync<HttpRequestException>(() => Service(client).DownloadAsync(Video, target, resolveAlternateMp4: Resolve));
            Check(versions.Count == 1 && lookups == 0, "zero retries do not trigger a source lookup or extra download");
            versions.Clear();
            await ExpectAsync<HttpRequestException>(() => RetryingService(client, 3).DownloadAsync(Video, target, resolveAlternateMp4: Resolve));
            Check(versions.Count == 3 && versions.All(v => v == HttpVersion.Version20) && lookups == 1 && !File.Exists(target),
                "persistent resets respect the configured attempt limit, exact protocol and one lookup per download");
        }

        lookups = 0;
        foreach (var failure in new[]
        {
            new HttpRequestException(HttpRequestError.SecureConnectionError, "Certificate error", new AuthenticationException()),
            new HttpRequestException(HttpRequestError.ConnectionError, "TCP reset", new SocketException((int)SocketError.ConnectionReset))
        })
        {
            using var client = Client(request =>
            {
                if (request.Version != HttpVersion.Version20) throw new InvalidOperationException("Unexpected protocol fallback.");
                throw failure;
            });
            client.DefaultRequestVersion = HttpVersion.Version20;
            await ExpectAsync<HttpRequestException>(() => RetryingService(client).DownloadAsync(Video,
                Path.Combine(Root, "not-tls-reset.mp4"), resolveAlternateMp4: Resolve));
        }
        Check(lookups == 0, "certificate failures and plain TCP resets cannot trigger TLS source switching");

        using var stop = new CancellationTokenSource();
        var attempts = 0;
        using var canceled = Client(_ => { attempts++; throw TlsReset(); });
        await ExpectAsync<OperationCanceledException>(() => RetryingService(canceled).DownloadAsync(Video,
            Path.Combine(Root, "tls-canceled.mp4"), cancellationToken: stop.Token, resolveAlternateMp4: _ =>
            {
                stop.Cancel();
                return Task.FromResult<Uri?>(new Uri("https://alternate.invalid/video.mp4"));
            }));
        Check(attempts == 1, "canceling during alternate source resolution prevents the retry from starting");
    }

    private static async Task CheckTlsQueueAsync()
    {
        var requests = new List<string>();
        using var client = Client(request =>
        {
            var uri = request.RequestUri!;
            requests.Add(uri.Host);
            if (request.Version != HttpVersion.Version20 || request.VersionPolicy != HttpVersionPolicy.RequestVersionOrLower)
                throw new InvalidOperationException("Expected client version and policy on the probe and both hosts.");
            if (uri.Host == "example.invalid") throw TlsReset();
            if (uri.Host != "alternate.invalid") throw new InvalidOperationException("Wrong format, scheme or quality.");
            return Response(HttpStatusCode.OK, Bytes("RECOVERED"));
        });
        client.DefaultRequestVersion = HttpVersion.Version20;
        var window = Setup(client, 1, "tls-recovery");
        try
        {
            SetField(window, "_downloadService", RetryingService(client));
            var first = Source("100");
            var alternate = new VideoSource { Url = "https://alternate.invalid/movie.mp4", Type = "video/mp4", Quality = 720 };
            Cache(window, "100", first,
                new VideoSource { Url = "https://lower.invalid/movie.mp4", Type = "video/mp4", Quality = 480 },
                new VideoSource { Url = "https://hls.invalid/movie.m3u8", Type = "application/x-mpegURL", Quality = 720 },
                new VideoSource { Url = "http://plain.invalid/movie.mp4", Type = "video/mp4", Quality = 720 },
                new VideoSource { Url = "https://127.0.0.1/movie.mp4", Type = "video/mp4", Quality = 720 },
                alternate);
            var item = Enqueue(window, "100", first);
            var target = (string)Get(item, "TargetPath")!;
            await Start(window).WaitAsync(TimeoutForTest);
            Check(requests.SequenceEqual(["example.invalid", "example.invalid", "alternate.invalid"]) &&
                  Get(item, "QueueState")?.ToString() == "Completed" && File.ReadAllText(target) == "RECOVERED" &&
                  (string?)Get(item, "Url") == alternate.Url && (int?)Get(item, "Quality") == 720,
                "queue switches to one validated same-quality HTTPS MP4 on a distinct host using the original target path");
        }
        finally { window.Close(); }

        var handlerType = typeof(HanimeHttpClientFactory).GetNestedType("SafeRedirectHandler", PrivateStatic)!;
        using var stub = new FuncHandler(request =>
        {
            if (request.RequestUri!.Host == "edge.invalid") throw TlsReset();
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://edge.invalid/video.mp4?token=test-secret");
            return redirect;
        });
        using var redirects = new HttpClient((HttpMessageHandler)Activator.CreateInstance(handlerType, stub)!);
        var failedWindow = Setup(redirects, 1, "tls-reset-failed");
        try
        {
            var first = Source("101");
            Cache(failedWindow, "101", first);
            var item = Enqueue(failedWindow, "101", first);
            await Start(failedWindow).WaitAsync(TimeoutForTest);
            var status = (string)Get(item, "QueueStatusText")!;
            var log = File.ReadAllText(AppPaths.LogFile);
            Check(Get(item, "QueueState")?.ToString() == "Error" && status.Contains("10054") &&
                  status.Contains("edge.invalid") && log.Contains("edge.invalid") &&
                  !status.Contains("test-secret") && !log.Contains("test-secret"),
                "queue and error log identify the actual TLS reset host after a redirect without recording its signed path");
        }
        finally { failedWindow.Close(); }
    }
}
