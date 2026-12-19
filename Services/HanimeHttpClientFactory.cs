using System.Net;
using System.Net.Http;
using Hanime1Downloader.CSharp.Models;

namespace Hanime1Downloader.CSharp.Services;

public sealed class HanimeHttpClientFactory
{
    internal const string TlsResetHostKey = "Hanime.TlsResetHost";

    public HttpClient Create(IReadOnlyList<BrowserCookieRecord> cookies, string siteHost = "hanime1.me", string? browserVersion = null)
    {
        var bridge = new CookieSessionBridge(siteHost);
        var innerHandler = new HttpClientHandler
        {
            CookieContainer = bridge.CreateCookieContainer(cookies),
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            MaxConnectionsPerServer = 8
        };

        var handler = new SafeRedirectHandler(innerHandler);
        var baseUrl = $"https://{siteHost}/";
        var client = new HttpClient(handler)
        {
            BaseAddress = new Uri(baseUrl),
            Timeout = TimeSpan.FromSeconds(30),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };

        var userAgent = BrowserIdentity.BuildUserAgent(browserVersion);
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "video/webm,video/ogg,video/*;q=0.9,application/ogg;q=0.7,audio/*;q=0.6,*/*;q=0.5");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en-US;q=0.8,en;q=0.7");
        client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip, deflate, br");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", baseUrl);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Ch-Ua", BrowserIdentity.BuildSecChUa(browserVersion));
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Ch-Ua-Mobile", "?0");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Ch-Ua-Platform", "\"Windows\"");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Dest", "video");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Mode", "no-cors");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
        return client;
    }

    /// <summary>
    /// 手动跟随 3xx 重定向，在发包前逐跳校验目标地址（防经由 30x 跳转到本机/私有网络 SSRF）。
    /// </summary>
    private sealed class SafeRedirectHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        private const int MaxRedirects = 10;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var currentRequest = request;
            var ownedRequest = false;
            try
            {
                for (var redirectCount = 0; redirectCount <= MaxRedirects; redirectCount++)
                {
                    var response = await base.SendAsync(currentRequest, cancellationToken).ConfigureAwait(false);
                    if (!IsRedirectStatus(response.StatusCode) || response.Headers.Location is null || currentRequest.RequestUri is null)
                    {
                        return response;
                    }

                    if (redirectCount == MaxRedirects)
                    {
                        return response;
                    }

                    var nextUri = response.Headers.Location.IsAbsoluteUri
                        ? response.Headers.Location
                        : new Uri(currentRequest.RequestUri, response.Headers.Location);
                    // 重定向前即执行 SSRF/协议校验，拒绝跳转到内网或非 HTTP(S) 协议。
                    DownloadService.ValidateHttpUrl(nextUri.AbsoluteUri);

                    var nextMethod = ResolveRedirectMethod(currentRequest.Method, response.StatusCode);
                    var nextRequest = CloneRequest(currentRequest, nextMethod, nextUri);
                    response.Dispose();

                    if (ownedRequest)
                    {
                        currentRequest.Dispose();
                    }

                    currentRequest = nextRequest;
                    ownedRequest = true;
                }

                throw new HttpRequestException("重定向次数过多。");
            }
            catch (HttpRequestException ex) when (DownloadRetryPolicy.IsTlsConnectionReset(ex))
            {
                // 记录发生重置的实际跳转主机，不包含媒体路径或签名参数。
                ex.Data[TlsResetHostKey] = currentRequest.RequestUri?.IdnHost;
                throw;
            }
            finally
            {
                if (ownedRequest)
                {
                    currentRequest.Dispose();
                }
            }
        }

        private static bool IsRedirectStatus(HttpStatusCode statusCode) => statusCode is
            HttpStatusCode.MovedPermanently or
            HttpStatusCode.Found or
            HttpStatusCode.SeeOther or
            HttpStatusCode.TemporaryRedirect or
            HttpStatusCode.PermanentRedirect;

        private static HttpMethod ResolveRedirectMethod(HttpMethod originalMethod, HttpStatusCode statusCode)
        {
            if (statusCode == HttpStatusCode.SeeOther && originalMethod != HttpMethod.Head)
            {
                return HttpMethod.Get;
            }

            if ((statusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found) && originalMethod == HttpMethod.Post)
            {
                return HttpMethod.Get;
            }

            return originalMethod;
        }

        private static HttpRequestMessage CloneRequest(HttpRequestMessage source, HttpMethod method, Uri targetUri)
        {
            var clone = new HttpRequestMessage(method, targetUri)
            {
                Version = source.Version,
                VersionPolicy = source.VersionPolicy
            };
            var sameAuthority = source.RequestUri is not null &&
                string.Equals(source.RequestUri.GetLeftPart(UriPartial.Authority), targetUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

            foreach (var header in source.Headers)
            {
                if (!sameAuthority &&
                    (header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                     header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            return clone;
        }
    }
}
