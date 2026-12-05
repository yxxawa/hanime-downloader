namespace Hanime1Downloader.CSharp.Services;

/// <summary>
/// Keeps the configured browser profile separate from the verified request origin.
/// Only the known com/me aliases may share a session; cookie domains are never rewritten.
/// </summary>
public sealed class SiteSessionContext
{
    private readonly string[] _trustedHosts;
    private Uri _baseUri;

    public SiteSessionContext(string siteHost)
    {
        var normalized = NormalizeHost(siteHost);
        _baseUri = new Uri($"https://{normalized}/");
        var host = WithoutWww(_baseUri.Host);
        _trustedHosts = host is "hanime1.com" or "hanime1.me"
            ? ["hanime1.com", "hanime1.me"]
            : [host];
    }

    public static string NormalizeHost(string? siteHost, string fallback = "hanime1.me")
    {
        if (string.IsNullOrWhiteSpace(siteHost))
        {
            return fallback;
        }

        var candidate = siteHost.Trim();
        if (Uri.TryCreate(candidate, UriKind.Absolute, out var absolute) &&
            !string.IsNullOrWhiteSpace(absolute.Host))
        {
            candidate = absolute.Host;
        }
        else
        {
            var slash = candidate.IndexOf('/');
            if (slash >= 0)
            {
                candidate = candidate[..slash];
            }
        }

        candidate = candidate.Trim().Trim('.').ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(candidate) &&
            Uri.CheckHostName(candidate) is UriHostNameType.Dns &&
            candidate.Contains('.') &&
            Uri.TryCreate($"https://{candidate}/", UriKind.Absolute, out var verified) &&
            verified.IsDefaultPort &&
            string.IsNullOrEmpty(verified.UserInfo))
        {
            return verified.Host.ToLowerInvariant();
        }

        return fallback;
    }

    // Uri is immutable. Readers (including background parsers) never access WebView2.
    public Uri BaseUri => Volatile.Read(ref _baseUri);

    public bool IsTrustedOrigin(Uri uri) =>
        uri.IsAbsoluteUri &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        _trustedHosts.Contains(WithoutWww(uri.Host), StringComparer.OrdinalIgnoreCase);

    public bool TryUpdateFromNavigation(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsTrustedOrigin(uri))
        {
            return false;
        }

        Volatile.Write(ref _baseUri, new Uri(uri.GetLeftPart(UriPartial.Authority) + "/"));
        return true;
    }

    public bool IsTrustedCookieDomain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return true;
        var normalized = domain.Trim().TrimStart('.');
        if (string.IsNullOrWhiteSpace(normalized) || !normalized.Contains('.'))
        {
            return false;
        }

        return _trustedHosts.Any(host =>
            DomainMatchesHost(host, normalized) ||
            (host.Count(c => c == '.') >= 2 && DomainMatchesHost(normalized, host)));
    }

    public static bool DomainMatchesHost(string domain, string host)
    {
        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var normalizedDomain = domain.Trim().TrimStart('.');
        var normalizedHost = host.Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(normalizedDomain) || string.IsNullOrWhiteSpace(normalizedHost))
        {
            return false;
        }

        return normalizedHost.Equals(normalizedDomain, StringComparison.OrdinalIgnoreCase) ||
               normalizedHost.EndsWith("." + normalizedDomain, StringComparison.OrdinalIgnoreCase);
    }

    private static string WithoutWww(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
}
