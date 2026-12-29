using System.Text.Json.Serialization;

namespace Kaeo.LlmProxy.Module.WebBrowsing.Core;

/// <summary>
/// The Web Browsing module's persisted configuration, held as key/value rows in
/// <c>mcp_web_browsing_settings</c>. Read fresh before every tool call so a change on the settings
/// page takes effect on the next call without a restart.
/// </summary>
public sealed class WebBrowsingSettings
{
    /// <summary>Engine to launch: <c>chromium</c>, <c>firefox</c> or <c>webkit</c>.</summary>
    public string Browser { get; set; } = BrowserKinds.Chromium;

    /// <summary>
    /// Run without a window. Turning this off is a debugging aid on a desktop host; the headless
    /// host has no display, so it stays headless regardless.
    /// </summary>
    public bool Headless { get; set; } = true;

    /// <summary>
    /// Per-session browser context is closed after this much time without a call, so a model that
    /// wanders off cannot leave a browser process running indefinitely.
    /// </summary>
    public int IdleTimeoutMinutes { get; set; } = 10;

    /// <summary>Timeout applied to a navigation and to waiting for an element.</summary>
    public int NavigationTimeoutSeconds { get; set; } = 30;

    /// <summary>Ceiling on the page text a single tool call returns.</summary>
    public int MaxTextChars { get; set; } = 20_000;

    /// <summary>Ceiling on a screenshot written to disk.</summary>
    public int MaxScreenshotBytes { get; set; } = 2_000_000;

    /// <summary>
    /// Permit private, loopback and link-local addresses. Off by default: without it the module is
    /// an SSRF probe against whatever network the proxy host sits on.
    /// </summary>
    public bool AllowLocalNetworks { get; set; }

    /// <summary>
    /// Expose <c>browse_click</c> and <c>browse_fill</c>. Off by default: interacting with a page
    /// is a side effect on someone else's site, so it has to be switched on deliberately.
    /// </summary>
    public bool InteractionToolsEnabled { get; set; }

    /// <summary>Expose <c>browse_screenshot</c>.</summary>
    public bool ScreenshotToolEnabled { get; set; } = true;

    /// <summary>Skip image, media and font requests. Faster, and keeps a page's text readable.</summary>
    public bool BlockImagesAndMedia { get; set; } = true;

    /// <summary>
    /// Override the User-Agent string. Empty means Playwright's own, which at least does not claim
    /// to be something it is not.
    /// </summary>
    public string UserAgent { get; set; } = string.Empty;

    /// <summary>
    /// Hosts the module may visit. Empty means any host that passes the network guard. A leading
    /// <c>*.</c> covers subdomains. A rule may be parked by disabling it, which keeps the pattern
    /// on the list without enforcing it.
    /// </summary>
    public List<DomainRule> AllowedDomains { get; set; } = [];

    /// <summary>
    /// Hosts the module may never visit, even when <see cref="AllowedDomains"/> names them or the
    /// allow list is empty. Always wins. A disabled deny rule is not enforced.
    /// </summary>
    public List<DomainRule> DeniedDomains { get; set; } = [];

    /// <summary>
    /// The browser executable to launch, for a host that cannot download Playwright's own build
    /// (an air-gapped container, say). Empty means use the installed Playwright browser.
    /// </summary>
    public string BrowserExecutablePath { get; set; } = string.Empty;

    /// <summary>True when the configured engine names a browser Playwright can launch.</summary>
    [JsonIgnore]
    public bool IsBrowserKnown => BrowserKinds.IsKnown(Browser);

    public static WebBrowsingSettings Default() => new();
}

/// <summary>The engines this build can launch, and the canonical spelling of each.</summary>
public static class BrowserKinds
{
    public const string Chromium = "chromium";
    public const string Firefox = "firefox";
    public const string WebKit = "webkit";

    /// <summary>Choices offered on the settings page, in the order they should appear.</summary>
    public static readonly string[] All = [Chromium, Firefox, WebKit];

    /// <summary>
    /// Normalises free text to one of <see cref="All"/>, or null when it names nothing launchable.
    /// </summary>
    public static string? Normalize(string? value)
    {
        string needle = (value ?? string.Empty).Trim().ToLowerInvariant();
        return needle switch
        {
            Chromium or "chrome" => Chromium,
            Firefox or "ff" => Firefox,
            WebKit => WebKit,
            _ => null,
        };
    }

    public static bool IsKnown(string? value) => Normalize(value) is not null;
}
