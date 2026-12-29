using System.Net;
using System.Net.Sockets;

namespace Kaeo.LlmProxy.Module.WebBrowsing.Core;

/// <summary>
/// The gate every URL passes before a browser is pointed at it: scheme, credentials, host policy
/// and — for a top-level navigation — the addresses the hostname actually resolves to.
/// </summary>
/// <remarks>
/// A real browser is a far more capable SSRF tool than an <see cref="HttpClient"/>: it follows
/// redirects, fetches sub-resources from third-party hosts, and will happily render an internal
/// dashboard. The checks therefore run twice — once on the URL the caller asked for, and again on
/// every request the page itself makes (see <see cref="BrowserSession"/>). Splitting the guard into
/// a synchronous policy half and an asynchronous DNS half keeps the policy unit-testable without
/// touching a resolver.
/// </remarks>
internal static class UrlGuard
{
    /// <summary>
    /// Parses and applies every check that needs no network: scheme, embedded credentials, a literal
    /// IP when local networks are blocked, and the domain allow/deny lists.
    /// </summary>
    /// <exception cref="WebBrowsingException">The URL is not acceptable.</exception>
    public static Uri Parse(string rawUrl, WebBrowsingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string raw = (rawUrl ?? string.Empty).Trim();
        if (raw.Length == 0)
            throw new WebBrowsingException("No URL was given.");

        // A missing scheme is the common case for "example.com", not an attack, so complete it
        // rather than reject it. Everything else stays exactly as written.
        if (!raw.Contains("://", StringComparison.Ordinal))
            raw = "https://" + raw.TrimStart('/');

        if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri)
            || string.IsNullOrEmpty(uri.Host))
        {
            throw new WebBrowsingException($"'{Truncate(rawUrl)}' is not a valid absolute URL.");
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new WebBrowsingException(
                $"Only http and https URLs can be browsed (got '{uri.Scheme}:'). "
                + "file:, data: and javascript: targets are refused.");
        }

        // Credentials in a URL would be echoed to the host and end up in the model's context.
        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new WebBrowsingException(
                "Credentials in a URL are not supported. Use the page's own login form.");

        string host = HostOf(uri);

        // RFC 6761 reserves localhost as loopback-only on every host that resolves it, so it can be
        // refused without a resolver. Waiting for the DNS half would leave a page's own
        // sub-resource requests — which skip it — free to reach a dashboard on the proxy's machine.
        if (settings.AllowLocalNetworks == false && IsLoopbackHostName(host))
        {
            throw new WebBrowsingException(
                $"'{host}' is the proxy's own machine. Enable 'Allow local networks' in the Web "
                + "Browsing settings to permit it.");
        }

        ApplyDomainPolicy(host, settings);

        // A literal address can be judged now; a name has to wait for the DNS half below.
        if (IPAddress.TryParse(host, out IPAddress? literal) && settings.AllowLocalNetworks == false)
            RequirePublic(literal, host);

        return uri;
    }

    /// <summary>
    /// Resolves the host and refuses it when any answer is private, loopback or link-local and
    /// local networks are blocked. Only worth doing for a top-level navigation; a page's own
    /// sub-resources are covered by the domain policy, which is re-checked per request.
    /// </summary>
    public static async Task ValidateNetworkAsync(Uri uri, WebBrowsingSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.AllowLocalNetworks) return;

        string host = HostOf(uri);
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            RequirePublic(literal, host);
            return;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            throw new WebBrowsingException($"Could not resolve host '{host}'.", ex);
        }

        if (addresses.Length == 0)
            throw new WebBrowsingException($"Host '{host}' has no address records.");

        // Conservative on purpose: a name that resolves to both a public and a private address is
        // treated as private, because the browser gets to pick which one it connects to.
        foreach (IPAddress address in addresses)
            RequirePublic(address, host);
    }

    /// <summary>
    /// Applies the allow/deny lists. Deny always wins, including over an explicit allow entry, so
    /// an operator can carve an exception out of a wildcard. A rule that has been disabled is kept
    /// on its list but not enforced, and an allow list whose every rule is disabled behaves like an
    /// empty one — anywhere public.
    /// </summary>
    /// <exception cref="WebBrowsingException">The host is not on the allow list, or is denied.</exception>
    public static void ApplyDomainPolicy(string host, WebBrowsingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        foreach (DomainRule rule in settings.DeniedDomains)
        {
            if (rule.IsEnabled && MatchesDomain(host, rule.Pattern))
                throw new WebBrowsingException($"'{host}' is on the module's denied host list.");
        }

        if (!settings.AllowedDomains.Any(rule => rule.IsEnabled)) return;

        foreach (DomainRule rule in settings.AllowedDomains)
        {
            if (rule.IsEnabled && MatchesDomain(host, rule.Pattern)) return;
        }

        throw new WebBrowsingException(
            $"'{host}' is not on the module's allowed host list. Add it in the Web Browsing "
            + "settings, or clear the list to allow any public host.");
    }

    /// <summary>
    /// Matches a hostname against one configured pattern. A bare <c>example.com</c> matches itself
    /// only; <c>*.example.com</c> matches subdomains as well but not the apex, so the operator has
    /// to say which they meant. Matching is case-insensitive and a trailing dot is ignored.
    /// </summary>
    public static bool MatchesDomain(string host, string pattern)
    {
        string needle = (host ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();
        string wild = (pattern ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();

        if (needle.Length == 0 || wild.Length == 0) return false;

        if (wild.StartsWith("*.", StringComparison.Ordinal))
        {
            string suffix = wild[1..]; // ".example.com"
            return needle.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && needle.Length > suffix.Length;
        }

        // A stray "*" with no dot is treated as the wildcard the operator clearly meant.
        if (wild == "*") return true;

        return needle == wild;
    }

    /// <summary>
    /// True when <paramref name="pattern"/> is something <see cref="MatchesDomain"/> can act on:
    /// <c>*</c>, or an optional <c>*.</c> followed by ordinary host-name labels. A pattern carrying a
    /// scheme, a path, a port or credentials would match nothing at all, which reads as "the rule is
    /// working" while leaving the host unprotected — so the settings page refuses it instead.
    /// </summary>
    public static bool IsWellFormedDomainPattern(string? pattern)
    {
        string value = (pattern ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();
        if (value.Length == 0 || value.Length > 253) return false;
        if (value == "*") return true;

        if (value.StartsWith("*.", StringComparison.Ordinal)) value = value[2..];
        if (value.Contains('*')) return false;

        foreach (char c in value)
        {
            if (char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-' || c == '.') continue;
            return false;
        }

        foreach (string label in value.Split('.'))
        {
            if (label.Length == 0 || label.Length > 63) return false;
            if (label[0] == '-' || label[^1] == '-') return false;
        }

        return true;
    }

    /// <summary>
    /// The checks cheap enough to run on every sub-resource a page asks for. A page loaded from a
    /// permitted public host can still embed an <c>img</c> pointing at the cloud metadata endpoint or
    /// at a dashboard on the proxy's own machine, and with an empty allow list the domain policy
    /// alone would let it through. DNS is deliberately not consulted: the top-level navigation
    /// already paid for that, and resolving every image would be slower than the site being visited.
    /// </summary>
    public static bool IsBlockedSubResource(Uri uri, WebBrowsingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.AllowLocalNetworks) return false;

        string host = HostOf(uri);
        if (IsLoopbackHostName(host)) return true;

        return IPAddress.TryParse(host, out IPAddress? literal) && IsPrivateOrLoopback(literal);
    }

    /// <summary>
    /// The host as <see cref="IPAddress.TryParse(string, out IPAddress?)"/> and the domain matcher
    /// want it: lower-cased, no trailing dot, and without the brackets <see cref="Uri"/> puts around
    /// an IPv6 literal. Leaving those on would make <c>https://[::1]/</c> look like a hostname to be
    /// resolved rather than the loopback address it is.
    /// </summary>
    public static string HostOf(Uri uri) => uri.IdnHost.TrimEnd('.').Trim('[', ']');

    /// <summary>
    /// Names that mean "this machine" by definition, so they need no resolver to judge.
    /// </summary>
    private static bool IsLoopbackHostName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    private static void RequirePublic(IPAddress address, string host)
    {
        if (!IsPrivateOrLoopback(address)) return;

        throw new WebBrowsingException(
            $"'{host}' resolves to {address}, a private, loopback or link-local address. Enable "
            + "'Allow local networks' in the Web Browsing settings to permit it.");
    }

    /// <summary>
    /// True for anything an SSRF probe would want: loopback, RFC1918, link-local (so the cloud
    /// metadata endpoint at 169.254.169.254), CGNAT, multicast and reserved ranges, plus the IPv6
    /// transition mechanisms that hide an IPv4 target inside an otherwise-public-looking address.
    /// </summary>
    public static bool IsPrivateOrLoopback(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (IPAddress.IsLoopback(address))
            return true;

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetwork)
            return IsPrivateIPv4(address.GetAddressBytes());

        byte[] bytes = address.GetAddressBytes();

        if (address.Equals(IPAddress.IPv6Any)) return true;
        if (bytes[0] == 0xFF) return true; // ff00::/8 multicast
        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal) return true;

        // NAT64 64:ff9b::/96 embeds the IPv4 target in the low 32 bits, so 64:ff9b::a9fe:a9fe
        // reaches 169.254.169.254. Re-check the embedded address or the guard leaks on NAT64 nets.
        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B
            && AllZero(bytes, 4, 8))
        {
            return IsPrivateIPv4([bytes[12], bytes[13], bytes[14], bytes[15]]);
        }

        // 6to4 2002::/16 embeds the IPv4 target in bytes 2..5.
        if (bytes[0] == 0x20 && bytes[1] == 0x02)
            return IsPrivateIPv4([bytes[2], bytes[3], bytes[4], bytes[5]]);

        // Teredo 2001::/32: bytes 4..7 are the server IPv4, bytes 12..15 the client IPv4 XOR 0xFF.
        if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            if (IsPrivateIPv4([bytes[4], bytes[5], bytes[6], bytes[7]]))
                return true;

            return IsPrivateIPv4([
                (byte)(bytes[12] ^ 0xFF), (byte)(bytes[13] ^ 0xFF),
                (byte)(bytes[14] ^ 0xFF), (byte)(bytes[15] ^ 0xFF)]);
        }

        return false;
    }

    private static bool IsPrivateIPv4(byte[] bytes)
    {
        if (bytes[0] == 0) return true;                          // 0.0.0.0/8
        if (bytes[0] == 127) return true;                        // 127.0.0.0/8 loopback, the whole block
        if (bytes[0] == 10) return true;                         // 10.0.0.0/8
        if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return true; // 172.16.0.0/12
        if (bytes[0] == 192 && bytes[1] == 168) return true;     // 192.168.0.0/16
        if (bytes[0] == 169 && bytes[1] == 254) return true;     // 169.254.0.0/16 link-local
        if (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) return true; // 100.64.0.0/10 CGNAT
        if (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0) return true; // 192.0.0.0/24
        if (bytes[0] == 198 && bytes[1] is 18 or 19) return true; // 198.18.0.0/15 benchmarking
        if (bytes[0] >= 224) return true;                        // multicast, reserved, broadcast

        return false;
    }

    private static bool AllZero(byte[] bytes, int start, int count)
    {
        for (int i = start; i < start + count; i++)
        {
            if (bytes[i] != 0) return false;
        }

        return true;
    }

    private static string Truncate(string? value)
    {
        string text = value ?? string.Empty;
        return text.Length <= 80 ? text : text[..80] + "...";
    }
}
