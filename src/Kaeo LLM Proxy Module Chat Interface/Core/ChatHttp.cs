using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace Kaeo.LlmProxy.Module.ChatInterface;

/// <summary>
/// Shared HTTP plumbing for every chat provider: one pooled static <see cref="HttpClient"/>,
/// per-request linked timeouts, capped response reads, and URL redaction so webhook tokens
/// never reach logs. Auth headers are set per request, never on DefaultRequestHeaders.
/// </summary>
internal static class ChatHttp
{
    private const int MaxResponseBytes = 1_000_000;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        SocketsHttpHandler handler = new()
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = RequestTimeout,
        };
    }

    /// <summary>POSTs a JSON body and returns the (capped) response body; throws on non-success status.</summary>
    public static Task<string> PostJsonAsync(string url, string json, Action<HttpRequestMessage>? configure, CancellationToken cancellationToken)
    {
        HttpRequestMessage request = new(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        configure?.Invoke(request);
        return SendAsync(request, cancellationToken);
    }

    /// <summary>POSTs a form-urlencoded body and returns the (capped) response body; throws on non-success status.</summary>
    public static Task<string> PostFormAsync(string url, IEnumerable<KeyValuePair<string, string>> form, Action<HttpRequestMessage>? configure, CancellationToken cancellationToken)
    {
        HttpRequestMessage request = new(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(form),
        };
        configure?.Invoke(request);
        return SendAsync(request, cancellationToken);
    }

    /// <summary>GETs a URL and returns the (capped) response body; throws on non-success status.</summary>
    public static Task<string> GetAsync(string url, Action<HttpRequestMessage>? configure, CancellationToken cancellationToken)
    {
        HttpRequestMessage request = new(HttpMethod.Get, url);
        configure?.Invoke(request);
        return SendAsync(request, cancellationToken);
    }

    private static async Task<string> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        using (CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeoutCts.CancelAfter(RequestTimeout);

            using HttpResponseMessage response = await Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            string body = await ReadCappedAsync(response, MaxResponseBytes, timeoutCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                string url = request.RequestUri?.ToString() ?? string.Empty;
                throw new HttpRequestException(
                    $"HTTP {(int)response.StatusCode} from {RedactUrl(url)}: {RedactText(Truncate(body, 300))}");
            }

            return body;
        }
    }

    /// <summary>Reads the response body as UTF-8 text, stopping after <paramref name="maxBytes"/> bytes.</summary>
    public static async Task<string> ReadCappedAsync(HttpResponseMessage response, int maxBytes, CancellationToken cancellationToken)
    {
        using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using MemoryStream buffer = new();

        byte[] chunk = new byte[8192];
        int total = 0;
        while (total < maxBytes)
        {
            int read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, maxBytes - total)), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
                break;
            buffer.Write(chunk, 0, read);
            total += read;
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // Known webhook URL shapes: the path marker and how many following segments are non-secret
    // resource ids worth keeping for diagnosis. The final segment is always treated as the
    // credential, so a shape with nothing after its kept ids is left untouched.
    private static readonly (string Marker, int KeepSegments)[] CredentialPathShapes =
    [
        ("/api/webhooks/", 1), // Discord: /api/webhooks/{webhookId}/{token}
        ("/services/", 2),     // Slack:   /services/{teamId}/{channelId}/{token}
        ("/webhookb2/", 0),    // Teams connector: everything after is credential material
        ("/webhook/", 0),      // Teams legacy connector
        ("/workflows/", 0),    // Teams Workflows / Power Automate HTTP trigger
    ];

    // Runs of token-shaped characters long enough to be a secret rather than a word.
    private static readonly Regex OpaqueTokenRegex = new(@"[A-Za-z0-9_-]{16,}", RegexOptions.Compiled);

    /// <summary>
    /// Strips the query string, fragment and any userinfo from a URL, then masks the path
    /// segments that carry credentials. Webhook secrets live in the query for Google Chat, in
    /// the path for Discord, Slack and legacy Teams connectors, and in a mix for Teams
    /// Workflows, so every known shape is masked from its marker onward and any remaining
    /// opaque-looking segment is masked as a fallback for unrecognised hosts.
    /// </summary>
    public static string RedactUrl(string url)
    {
        if (string.IsNullOrEmpty(url))
            return string.Empty;

        string path = url;
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            path = uri.GetLeftPart(UriPartial.Path);
        }
        else
        {
            // Not a parseable absolute URL: cut at the first query/fragment marker defensively.
            int cut = path.IndexOfAny(['?', '#']);
            if (cut >= 0)
                path = path[..cut];
        }

        return RedactPath(path);
    }

    private static string RedactPath(string path)
    {
        foreach ((string marker, int keep) in CredentialPathShapes)
        {
            int index = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
                continue;

            string head = path[..(index + marker.Length)];
            string[] segments = path[(index + marker.Length)..].Split('/', StringSplitOptions.RemoveEmptyEntries);

            // Nothing beyond the non-secret ids means there is no credential in this URL.
            if (segments.Length <= keep)
                return path;

            // The remaining segments are the credential; keep only the shape's non-secret ids.
            return keep > 0
                ? head + string.Join('/', segments[..keep]) + "/***"
                : head + "***";
        }

        if (path.Length == 0)
            return path;

        string[] parts = path.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            if (IsOpaqueToken(parts[i]))
                parts[i] = "***";
        }

        return string.Join('/', parts);
    }

    /// <summary>
    /// True for segments that look like an opaque identifier: long, restricted to the charset
    /// tokens use, and containing a digit. Resource words ("messages", "incomingwebhook")
    /// have no digits and stay visible so errors remain diagnosable.
    /// </summary>
    private static bool IsOpaqueToken(string segment)
    {
        if (segment.Length < 16)
            return false;

        bool hasDigit = false;
        foreach (char c in segment)
        {
            if (c is >= '0' and <= '9')
                hasDigit = true;
            else if (!char.IsAsciiLetter(c) && c != '-' && c != '_')
                return false;
        }

        return hasDigit;
    }

    /// <summary>
    /// Masks token-shaped runs in free text. Provider error bodies occasionally echo the
    /// request URL (and therefore the webhook secret) back to us, and that body is included
    /// in the message returned to the model.
    /// </summary>
    public static string RedactText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        return OpaqueTokenRegex.Replace(text, match =>
        {
            foreach (char c in match.Value)
            {
                if (c is >= '0' and <= '9')
                    return "***";
            }

            return match.Value;
        });
    }

    /// <summary>Sets a per-request Bearer authorization header.</summary>
    public static void SetBearer(HttpRequestMessage request, string token) =>
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

    /// <summary>Truncates text to <paramref name="maxChars"/> characters with an ellipsis marker.</summary>
    public static string Truncate(string text, int maxChars) =>
        text.Length <= maxChars ? text : string.Concat(text.AsSpan(0, maxChars), "…");
}