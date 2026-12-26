using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Playwright;

namespace Kaeo.LlmProxy.Module.WebBrowsing.Core;

/// <summary>
/// One MCP session's slice of the browser: a private <see cref="IBrowserContext"/> (its own cookie
/// jar, storage and request interception) with a single page. Two models browsing at once therefore
/// cannot see each other's cookies or login state.
/// </summary>
/// <remarks>
/// Everything goes through <see cref="RunAsync"/> so calls on one session are serialised —
/// Playwright's page objects are not safe to drive concurrently — and so the request guard always
/// sees the settings that were current when the call started.
/// </remarks>
internal sealed class BrowserSession : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentQueue<string> _blocked = new();
    private readonly Func<WebBrowsingSettings> _currentSettings;
    private readonly BrowserPool _pool;

    private IBrowserContext? _context;
    private IPage? _page;
    private string _contextSignature = string.Empty;
    private long _blockedCount;

    public BrowserSession(BrowserPool pool, Func<WebBrowsingSettings> currentSettings)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _currentSettings = currentSettings ?? throw new ArgumentNullException(nameof(currentSettings));
    }

    /// <summary>When the session last did anything, for the manager's idle sweep.</summary>
    public DateTime LastUsedUtc { get; private set; } = DateTime.UtcNow;

    /// <summary>Requests refused by the guard since the session opened. Bounded; newest first.</summary>
    public IReadOnlyList<string> RecentBlocked => _blocked.ToArray();

    public long BlockedCount => Interlocked.Read(ref _blockedCount);

    /// <summary>
    /// Runs <paramref name="work"/> against this session's page with the gate held, creating the
    /// context and page on first use and rebuilding the context if a setting that requires it
    /// changed.
    /// </summary>
    public async Task<T> RunAsync<T>(
        Func<BrowserSession, IPage, WebBrowsingSettings, Task<T>> work,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            WebBrowsingSettings settings = _currentSettings();
            IPage page = await EnsurePageAsync(settings, cancellationToken).ConfigureAwait(false);

            LastUsedUtc = DateTime.UtcNow;
            T result = await work(this, page, settings).ConfigureAwait(false);
            LastUsedUtc = DateTime.UtcNow;
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Closes the page and context but keeps the browser, so the session can start again.</summary>
    public async Task ResetAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseContextAsync().ConfigureAwait(false);
            _blocked.Clear();
            Interlocked.Exchange(ref _blockedCount, 0);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal void NoteBlocked(string url)
    {
        Interlocked.Increment(ref _blockedCount);
        _blocked.Enqueue(url);
        while (_blocked.Count > 20) _blocked.TryDequeue(out _);
    }

    private async Task<IPage> EnsurePageAsync(WebBrowsingSettings settings, CancellationToken cancellationToken)
    {
        if (_page is not null && !_page.IsClosed && _context is not null)
            return _page;

        // A user-agent override is baked into the context, so changing it needs a new one.
        string signature = settings.UserAgent.Trim();
        if (_context is not null && _contextSignature != signature)
            await CloseContextAsync().ConfigureAwait(false);

        if (_context is null)
        {
            IBrowser browser = await _pool.GetBrowserAsync(settings, cancellationToken).ConfigureAwait(false);

            BrowserNewContextOptions options = new()
            {
                // Deliberately not ignoring certificate errors: a proxy that silently accepted them
                // would hand the model content from a host nobody vouched for.
                IgnoreHTTPSErrors = false,
                BypassCSP = false,
            };

            if (!string.IsNullOrEmpty(signature)) options.UserAgent = signature;

            IBrowserContext context = await browser.NewContextAsync(options).ConfigureAwait(false);
            context.SetDefaultTimeout(settings.NavigationTimeoutSeconds * 1000f);

            // The guard runs again on every request the page itself makes. This is what closes the
            // two holes a check on the entered URL alone leaves: a redirect that lands somewhere
            // else, and sub-resources pulled from a host the allow list never named. The handler
            // reads the live settings, so a list edited mid-session applies to the next request.
            await context.RouteAsync("**/*", route => HandleRequestAsync(route, _currentSettings())).ConfigureAwait(false);

            _context = context;
            _contextSignature = signature;
        }

        _page = await _context.NewPageAsync().ConfigureAwait(false);
        _page.SetDefaultTimeout(settings.NavigationTimeoutSeconds * 1000f);
        return _page;
    }

    private async Task HandleRequestAsync(IRoute route, WebBrowsingSettings settings)
    {
        IRequest request = route.Request;

        try
        {
            // A page can reach any scheme through a sub-resource, and only http(s) is ever wanted.
            if (!request.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                && !request.Url.StartsWith("ws", StringComparison.OrdinalIgnoreCase))
            {
                NoteBlocked(request.Url);
                await route.AbortAsync().ConfigureAwait(false);
                return;
            }

            if (!Uri.TryCreate(request.Url, UriKind.Absolute, out Uri? uri)
                || string.IsNullOrEmpty(uri.Host))
            {
                NoteBlocked(request.Url);
                await route.AbortAsync().ConfigureAwait(false);
                return;
            }

            try
            {
                UrlGuard.ApplyDomainPolicy(UrlGuard.HostOf(uri), settings);

                // The allow list says which hosts are wanted; this says which ones are never safe,
                // so a permitted page cannot embed its way into the proxy's own network.
                if (UrlGuard.IsBlockedSubResource(uri, settings))
                {
                    NoteBlocked(request.Url);
                    await route.AbortAsync().ConfigureAwait(false);
                    return;
                }
            }
            catch (WebBrowsingException)
            {
                // Refuse quietly. A page whose assets are blocked will look broken; that is the
                // point of the allow list, and the count is reported to the caller.
                NoteBlocked(request.Url);
                await route.AbortAsync().ConfigureAwait(false);
                return;
            }

            if (settings.BlockImagesAndMedia
                && request.ResourceType is "image" or "media" or "font")
            {
                await route.AbortAsync().ConfigureAwait(false);
                return;
            }

            await route.ContinueAsync().ConfigureAwait(false);
        }
        catch (PlaywrightException)
        {
            // The request was already handled or the page moved on; nothing left to decide.
        }
        catch (Exception)
        {
            // Never let a fault in the guard turn into a hung request. Fail closed instead.
            try
            {
                NoteBlocked(request.Url);
                await route.AbortAsync().ConfigureAwait(false);
            }
            catch (PlaywrightException)
            {
            }
        }
    }

    private async Task CloseContextAsync()
    {
        IPage? page = _page;
        IBrowserContext? context = _context;
        _page = null;
        _context = null;
        _contextSignature = string.Empty;

        if (page is not null && !page.IsClosed)
        {
            try { await page.CloseAsync().ConfigureAwait(false); } catch (PlaywrightException) { }
        }

        if (context is not null)
        {
            try { await context.CloseAsync().ConfigureAwait(false); } catch (PlaywrightException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseContextAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    // ── Page reading ─────────────────────────────────────────────────────────

    /// <summary>
    /// Reads the page as plain text. <c>innerText</c> is what a reader actually sees — script and
    /// style content excluded — with <c>textContent</c> as a fallback for a document with no body.
    /// </summary>
    public static async Task<string> ReadTextAsync(IPage page, int maxChars, CancellationToken cancellationToken)
    {
        string script = """
            () => {
                if (!document.body) return '';
                const text = document.body.innerText;
                return typeof text === 'string' ? text : (document.body.textContent || '');
            }
            """;

        string text = await page.EvaluateAsync<string>(script).ConfigureAwait(false) ?? string.Empty;
        cancellationToken.ThrowIfCancellationRequested();

        // Collapse the runs of blank lines a real page produces so the ceiling buys the model
        // actual content instead of whitespace.
        text = NormaliseWhitespace(text);

        return text.Length <= maxChars
            ? text
            : text[..maxChars] + $"\n\n[... truncated at {maxChars:N0} of {text.Length:N0} characters]";
    }

    /// <summary>Every anchor with an href, as absolute URLs, in document order.</summary>
    public static async Task<IReadOnlyList<PageLink>> ReadLinksAsync(IPage page, int maxChars, CancellationToken cancellationToken)
    {
        string script = """
            () => {
                const seen = new Set();
                const out = [];
                for (const a of document.querySelectorAll('a[href]')) {
                    const href = a.href;
                    if (!href || seen.has(href)) continue;
                    seen.add(href);
                    out.push({ href, text: (a.innerText || a.textContent || '').trim().replace(/\s+/g, ' ') });
                }
                return JSON.stringify(out);
            }
            """;

        string json = await page.EvaluateAsync<string>(script).ConfigureAwait(false) ?? "[]";
        cancellationToken.ThrowIfCancellationRequested();

        List<PageLink> links = [];
        int budget = maxChars;

        try
        {
            List<RawLink>? raw = JsonSerializer.Deserialize<List<RawLink>>(json);
            foreach (RawLink? entry in raw ?? [])
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.Href)) continue;

                string text = NormaliseWhitespace(entry.Text ?? string.Empty);
                if (text.Length > 200) text = text[..200] + "...";

                budget -= entry.Href.Length + text.Length;
                if (budget <= 0) break;

                links.Add(new PageLink(entry.Href, text));
            }
        }
        catch (JsonException)
        {
            // A page that returns something unexpected simply yields no links.
        }

        return links;
    }

    private static string NormaliseWhitespace(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal)
             .Replace('\r', '\n')
             .Replace("\t", " ", StringComparison.Ordinal)
             .Replace("\n\n\n", "\n\n", StringComparison.Ordinal)
             .Trim();

    private sealed class RawLink
    {
        public string? Href { get; set; }
        public string? Text { get; set; }
    }
}

/// <summary>A link found on a page.</summary>
internal sealed record PageLink(string Href, string Text);

/// <summary>What a navigation returned, ready to be framed for the model.</summary>
internal sealed class PageSnapshot
{
    public required string Url { get; init; }
    public required string Title { get; init; }
    public int? StatusCode { get; init; }
    public required string Text { get; init; }
    public IReadOnlyList<PageLink> Links { get; init; } = [];
    public long BlockedCount { get; init; }

    /// <summary>Renders the snapshot as the text a tool returns.</summary>
    public string Describe(bool includeLinks)
    {
        System.Text.StringBuilder builder = new();
        builder.Append("URL: ").Append(Url).Append('\n');
        builder.Append("Title: ").Append(string.IsNullOrWhiteSpace(Title) ? "(no title)" : Title).Append('\n');
        if (StatusCode is int status)
            builder.Append("Status: ").Append(status.ToString(CultureInfo.InvariantCulture)).Append('\n');
        if (BlockedCount > 0)
            builder.Append("Blocked requests: ").Append(BlockedCount.ToString(CultureInfo.InvariantCulture))
                   .Append(" (denied hosts, or non-http schemes)").Append('\n');
        builder.Append('\n');

        if (includeLinks && Links.Count > 0)
        {
            builder.Append("Links:").Append('\n');
            foreach (PageLink link in Links)
            {
                builder.Append("- ").Append(link.Text.Length > 0 ? link.Text : "(no text)")
                       .Append(" -> ").Append(link.Href).Append('\n');
            }

            builder.Append('\n');
        }

        builder.Append(Text);
        return builder.ToString();
    }
}
