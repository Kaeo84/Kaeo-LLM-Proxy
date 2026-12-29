using System.Net;
using System.Text.Json.Nodes;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Module.WebBrowsing;
using Kaeo.LlmProxy.Module.WebBrowsing.Core;
using Kaeo.LlmProxy.Module.WebBrowsing.Mcp;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Modules;

/// <summary>
/// Covers the Web Browsing module's security-relevant surface: what the URL guard will and will not
/// let a real browser point at, how the domain allow/deny lists match, how the persisted settings are
/// clamped and normalised, and how the settings document is validated. No test launches a browser —
/// a build agent has no Playwright browsers installed, and the guard is the part that would leak.
/// </summary>
public sealed class WebBrowsingModuleTests : IDisposable
{
    private readonly Fixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    private IModuleSettingsJson SettingsJson => _fixture.Module;

    private static WebBrowsingSettings Settings(bool allowLocal = false) => new() { AllowLocalNetworks = allowLocal };

    // ── Module identity ──────────────────────────────────────────────────────

    [Fact]
    public void Module_ReportsAStableIdentity()
    {
        Assert.Equal("kaeo.web-browsing", _fixture.Module.Id);
        Assert.Equal("Web Browsing", _fixture.Module.Name);
        // The build number, not the declared constant — see ModuleVersionTests.
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", ((IKaeoModule)_fixture.Module).Version);
    }

    [Fact]
    public void Initialize_IsIdempotentAndLeavesDefaultSettings()
    {
        _fixture.Module.Initialize(_fixture.Context);

        WebBrowsingSettings settings = _fixture.Module.CurrentSettings();

        Assert.Equal(BrowserKinds.Chromium, settings.Browser);
        Assert.True(settings.Headless);
        Assert.False(settings.AllowLocalNetworks);
        Assert.False(settings.InteractionToolsEnabled);
        Assert.True(settings.ScreenshotToolEnabled);
        Assert.Empty(settings.AllowedDomains);
        Assert.Empty(settings.DeniedDomains);
    }

    [Fact]
    public void CreateMcpToolTargets_ContributesATargetPerSession()
    {
        IReadOnlyList<object> targets = _fixture.Module.CreateMcpToolTargets(new McpSessionInfo("session-1", "127.0.0.1"));

        Assert.Single(targets);
        Assert.IsType<WebBrowsingTools>(targets[0]);
    }

    // ── UrlGuard.Parse: scheme and credential refusals ───────────────────────

    [Theory]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("gopher://example.com:70/")]
    [InlineData("ftp://example.com/file")]
    public void Parse_RefusesAnythingThatIsNotAWebUrl(string url)
    {
        // A file: URL has no host, so it fails the parse; javascript: and data: have no "://" and
        // get the https:// prefix, which leaves them unparseable too. Either way nothing escapes.
        Assert.Throws<WebBrowsingException>(() => UrlGuard.Parse(url, Settings()));
    }

    [Theory]
    [InlineData("gopher://example.com:70/")]
    [InlineData("ftp://example.com/file")]
    public void Parse_NamesTheSchemeWhenTheUrlIsWellFormedButNotWeb(string url)
    {
        WebBrowsingException ex = Assert.Throws<WebBrowsingException>(() => UrlGuard.Parse(url, Settings()));

        Assert.Contains("Only http and https", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_RefusesCredentialsEmbeddedInTheUrl()
    {
        // They would be echoed to the host in the request and land in the model's context.
        WebBrowsingException ex = Assert.Throws<WebBrowsingException>(
            () => UrlGuard.Parse("https://admin:hunter2@example.com/admin", Settings()));

        Assert.Contains("Credentials", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Parse_RefusesAnEmptyUrl(string? url)
    {
        Assert.Throws<WebBrowsingException>(() => UrlGuard.Parse(url!, Settings()));
    }

    [Theory]
    [InlineData("example.com", "https://example.com/")]
    [InlineData("example.com/path", "https://example.com/path")]
    [InlineData("  example.com  ", "https://example.com/")]
    public void Parse_CompletesAMissingSchemeWithHttps(string url, string expected)
    {
        Uri uri = UrlGuard.Parse(url, Settings());

        Assert.Equal(expected, uri.AbsoluteUri);
    }

    [Fact]
    public void Parse_KeepsAnExplicitHttpUrlAsWritten()
    {
        Uri uri = UrlGuard.Parse("http://example.com:8080/a?b=1", Settings());

        Assert.Equal("http", uri.Scheme);
        Assert.Equal(8080, uri.Port);
        Assert.Equal("/a?b=1", uri.PathAndQuery);
    }

    // ── UrlGuard: literal addresses judged without DNS ───────────────────────

    [Theory]
    [InlineData("https://127.0.0.1/admin")]
    [InlineData("https://127.5.5.5/admin")]
    [InlineData("https://10.0.0.5/")]
    [InlineData("https://172.16.0.1/")]
    [InlineData("https://192.168.1.1/")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://100.64.0.1/")]
    [InlineData("https://[::1]/")]
    [InlineData("https://[fd00::1234]/")]
    [InlineData("https://[fe80::1]/")]
    public void Parse_RefusesALiteralPrivateAddressWhenLocalNetworksAreBlocked(string url)
    {
        WebBrowsingException ex = Assert.Throws<WebBrowsingException>(() => UrlGuard.Parse(url, Settings()));

        Assert.Contains("private, loopback or link-local", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://localhost:11434/")]
    [InlineData("https://LOCALHOST/admin")]
    [InlineData("https://dashboard.localhost/")]
    public void Parse_RefusesLocalhostByNameWithoutWaitingForDns(string url)
    {
        WebBrowsingException ex = Assert.Throws<WebBrowsingException>(() => UrlGuard.Parse(url, Settings()));

        Assert.Contains("proxy's own machine", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_AllowsLocalhostOnceLocalNetworksAreEnabled()
    {
        Assert.Equal("localhost", UrlGuard.Parse("https://localhost:11434/", Settings(allowLocal: true)).Host);
    }

    [Theory]
    [InlineData("https://169.254.169.254/latest/meta-data/", true)]
    [InlineData("https://127.0.0.1/admin", true)]
    [InlineData("https://127.5.5.5/admin", true)]
    [InlineData("https://localhost/metrics", true)]
    [InlineData("https://[::1]/", true)]
    [InlineData("https://10.1.2.3/", true)]
    [InlineData("https://example.com/script.js", false)]
    [InlineData("https://93.184.216.34/script.js", false)]
    public void IsBlockedSubResource_StopsAPermittedPageEmbeddingItsWayInward(string url, bool expected)
    {
        // With an empty allow list the domain policy lets anything through, so this is the only
        // thing standing between an <img src> on a public page and the metadata endpoint.
        Uri uri = new(url);

        Assert.Equal(expected, UrlGuard.IsBlockedSubResource(uri, Settings()));
    }

    [Fact]
    public void IsBlockedSubResource_StandsDownWhenLocalNetworksAreEnabled()
    {
        Assert.False(UrlGuard.IsBlockedSubResource(new Uri("https://169.254.169.254/"), Settings(allowLocal: true)));
    }

    [Theory]
    [InlineData("https://127.0.0.1/admin", "127.0.0.1")]
    [InlineData("https://[::1]/", "::1")]
    [InlineData("https://EXAMPLE.COM./x", "example.com")]
    public void HostOf_StripsWhatTheMatcherCannotUse(string url, string expected)
    {
        Assert.Equal(expected, UrlGuard.HostOf(new Uri(url)));
    }

    [Fact]
    public void Parse_AllowsALiteralPrivateAddressOnceLocalNetworksAreEnabled()
    {
        Uri uri = UrlGuard.Parse("https://127.0.0.1:11434/", Settings(allowLocal: true));

        Assert.Equal("127.0.0.1", uri.Host);
    }

    [Fact]
    public void Parse_StillAppliesTheDomainPolicyToLocalAddresses()
    {
        // Enabling local networks opens the address range, not the host list.
        WebBrowsingSettings settings = Settings(allowLocal: true);
        settings.AllowedDomains = ["example.com"];

        Assert.Throws<WebBrowsingException>(() => UrlGuard.Parse("https://127.0.0.1/", settings));
    }

    // ── UrlGuard: domain policy ──────────────────────────────────────────────

    [Fact]
    public void Parse_AppliesTheAllowListCaseInsensitively()
    {
        WebBrowsingSettings settings = Settings();
        settings.AllowedDomains = ["example.com"];

        Assert.Equal("https://example.com/", UrlGuard.Parse("https://EXAMPLE.COM/", settings).AbsoluteUri);
        Assert.Throws<WebBrowsingException>(() => UrlGuard.Parse("https://notexample.com/", settings));
    }

    [Fact]
    public void ApplyDomainPolicy_DenyWinsOverAnExplicitAllow()
    {
        WebBrowsingSettings settings = Settings();
        settings.AllowedDomains = ["*.example.com"];
        settings.DeniedDomains = ["secrets.example.com"];

        UrlGuard.ApplyDomainPolicy("app.example.com", settings);

        WebBrowsingException ex = Assert.Throws<WebBrowsingException>(
            () => UrlGuard.ApplyDomainPolicy("secrets.example.com", settings));
        Assert.Contains("denied", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ApplyDomainPolicy_DenyWinsWhenTheAllowListIsEmpty()
    {
        WebBrowsingSettings settings = Settings();
        settings.DeniedDomains = ["internal.example.com"];

        UrlGuard.ApplyDomainPolicy("anything.at.all", settings);
        Assert.Throws<WebBrowsingException>(() => UrlGuard.ApplyDomainPolicy("internal.example.com", settings));
    }

    [Fact]
    public void ApplyDomainPolicy_SkipsADisabledAllowRule()
    {
        // A parked rule is kept on the list but not enforced, so its host is no longer reachable
        // while any other rule still bounds the list.
        WebBrowsingSettings settings = Settings();
        settings.AllowedDomains = ["example.com", new DomainRule { Pattern = "other.test", IsEnabled = false }];

        UrlGuard.ApplyDomainPolicy("example.com", settings);
        Assert.Throws<WebBrowsingException>(() => UrlGuard.ApplyDomainPolicy("other.test", settings));
    }

    [Fact]
    public void ApplyDomainPolicy_SkipsADisabledDenyRule()
    {
        WebBrowsingSettings settings = Settings();
        settings.AllowedDomains = ["*.example.com"];
        settings.DeniedDomains = [new DomainRule { Pattern = "secrets.example.com", IsEnabled = false }];

        Assert.Equal(
            "secrets.example.com",
            UrlGuard.Parse("https://secrets.example.com/", settings).Host);
    }

    [Fact]
    public void ApplyDomainPolicy_TreatsAnAllDisabledAllowListAsAnywherePublic()
    {
        // The empty-list gate asks whether any rule is in force, not whether rows exist.
        WebBrowsingSettings settings = Settings();
        settings.AllowedDomains = [new DomainRule { Pattern = "example.com", IsEnabled = false }];

        UrlGuard.ApplyDomainPolicy("anything.at.all", settings);
    }

    [Theory]
    [InlineData("example.com", "example.com", true)]
    [InlineData("EXAMPLE.com", "example.com", true)]
    [InlineData("example.com.", "example.com", true)]
    [InlineData("example.com", "example.com.", true)]
    [InlineData("www.example.com", "example.com", false)]
    [InlineData("www.example.com", "*.example.com", true)]
    [InlineData("deep.sub.example.com", "*.example.com", true)]
    [InlineData("example.com", "*.example.com", false)]
    [InlineData("notexample.com", "*.example.com", false)]
    [InlineData("notexample.com", "example.com", false)]
    [InlineData("anything.example", "*", true)]
    [InlineData("example.com", "*", true)]
    [InlineData("example.com", "", false)]
    [InlineData("", "example.com", false)]
    [InlineData("example.com", "*.example.com.*", false)]
    public void MatchesDomain_FollowsTheDocumentedWildcardRules(string host, string pattern, bool expected)
    {
        Assert.Equal(expected, UrlGuard.MatchesDomain(host, pattern));
    }

    [Theory]
    [InlineData("example.com", true)]
    [InlineData("sub.example.com", true)]
    [InlineData("*.example.com", true)]
    [InlineData("*", true)]
    [InlineData("EXAMPLE.COM", true)]
    [InlineData("example.com.", true)]
    [InlineData("xn--80ak6aa92e.com", true)]
    [InlineData("a-b.example.com", true)]
    [InlineData("https://example.com", false)]
    [InlineData("example.com:8080", false)]
    [InlineData("user@example.com", false)]
    [InlineData("example.com/path", false)]
    [InlineData("exa mple.com", false)]
    [InlineData("-example.com", false)]
    [InlineData("example-.com", false)]
    [InlineData(".example.com", false)]
    [InlineData("example..com", false)]
    [InlineData("**", false)]
    [InlineData("a*.example.com", false)]
    [InlineData("192.168.1.1", true)]
    [InlineData("::1", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void IsWellFormedDomainPattern_AcceptsOnlyWhatTheMatcherCanActOn(string? pattern, bool expected)
    {
        Assert.Equal(expected, UrlGuard.IsWellFormedDomainPattern(pattern));
    }

    // ── UrlGuard: address classification ─────────────────────────────────────

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.5.5.5")]
    [InlineData("0.0.0.0")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("100.127.255.255")]
    [InlineData("192.0.0.1")]
    [InlineData("198.18.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("239.1.1.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456::1")]
    [InlineData("fec0::1")]
    [InlineData("ff02::1")]
    [InlineData("64:ff9b::7f00:1")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("2002:7f00:0001::")]
    [InlineData("2002:c0a8:0001::")]
    // Teredo carrying a private client IPv4: ~3f57:fefe decodes to 192.168.1.1
    [InlineData("2001:0000:4136:e378:8000:63bf:3f57:fefe")]
    [InlineData("::ffff:127.0.0.1")]
    public void IsPrivateOrLoopback_FlagsEveryAddressAnSsrfProbeWants(string text)
    {
        Assert.True(UrlGuard.IsPrivateOrLoopback(IPAddress.Parse(text)));
    }

    [Theory]
    [InlineData("93.184.216.34")]
    [InlineData("8.8.8.8")]
    [InlineData("172.15.0.1")]
    [InlineData("172.32.0.1")]
    [InlineData("100.63.0.1")]
    [InlineData("100.128.0.1")]
    [InlineData("192.0.1.1")]
    [InlineData("198.17.0.1")]
    [InlineData("198.20.0.1")]
    [InlineData("203.0.113.9")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946")]
    [InlineData("64:ff9b::d904:2201")]
    [InlineData("2002:5148:0001::")]
    public void IsPrivateOrLoopback_LeavesPublicAddressesAlone(string text)
    {
        Assert.False(UrlGuard.IsPrivateOrLoopback(IPAddress.Parse(text)));
    }

    [Fact]
    public void IsPrivateOrLoopback_RejectsNull()
    {
        Assert.Throws<ArgumentNullException>(() => UrlGuard.IsPrivateOrLoopback(null!));
    }

    // ── BrowserKinds ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData("chromium", "chromium")]
    [InlineData("Chrome", "chromium")]
    [InlineData(" CHROMIUM ", "chromium")]
    [InlineData("firefox", "firefox")]
    [InlineData("FF", "firefox")]
    [InlineData("webkit", "webkit")]
    [InlineData("WebKit", "webkit")]
    [InlineData("safari", null)]
    [InlineData("edge", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void BrowserKinds_NormalizeMapsOnlyLaunchableEngines(string? value, string? expected)
    {
        Assert.Equal(expected, BrowserKinds.Normalize(value));
        Assert.Equal(expected is not null, BrowserKinds.IsKnown(value));
    }

    // ── Repository persistence ───────────────────────────────────────────────

    [Fact]
    public void SaveSettings_RoundTripsEveryField()
    {
        WebBrowsingSettings settings = new()
        {
            Browser = "firefox",
            Headless = false,
            IdleTimeoutMinutes = 33,
            NavigationTimeoutSeconds = 44,
            MaxTextChars = 12_345,
            MaxScreenshotBytes = 3_456_789,
            AllowLocalNetworks = true,
            InteractionToolsEnabled = true,
            ScreenshotToolEnabled = false,
            BlockImagesAndMedia = false,
            UserAgent = "custom-agent/1.0",
            AllowedDomains = ["example.com", "*.sub.example.com"],
            DeniedDomains = ["internal.example.com"],
            BrowserExecutablePath = @"C:\browsers\firefox.exe",
        };

        _fixture.Repository.SaveSettings(settings);
        WebBrowsingSettings loaded = _fixture.Repository.LoadSettings();

        Assert.Equal("firefox", loaded.Browser);
        Assert.False(loaded.Headless);
        Assert.Equal(33, loaded.IdleTimeoutMinutes);
        Assert.Equal(44, loaded.NavigationTimeoutSeconds);
        Assert.Equal(12_345, loaded.MaxTextChars);
        Assert.Equal(3_456_789, loaded.MaxScreenshotBytes);
        Assert.True(loaded.AllowLocalNetworks);
        Assert.True(loaded.InteractionToolsEnabled);
        Assert.False(loaded.ScreenshotToolEnabled);
        Assert.False(loaded.BlockImagesAndMedia);
        Assert.Equal("custom-agent/1.0", loaded.UserAgent);
        Assert.Equal(["example.com", "*.sub.example.com"], loaded.AllowedDomains.Select(r => r.Pattern));
        Assert.All(loaded.AllowedDomains, rule => Assert.True(rule.IsEnabled));
        Assert.Equal(["internal.example.com"], loaded.DeniedDomains.Select(r => r.Pattern));
        Assert.Equal(@"C:\browsers\firefox.exe", loaded.BrowserExecutablePath);
    }

    [Fact]
    public void SaveSettings_WithEmptyDomainListsReadsBackEmpty()
    {
        // A stored "[]" used to fall through to the plain-text reading and come back as a host
        // literally named "[]", which then failed the settings round-trip test.
        _fixture.Repository.SaveSettings(new WebBrowsingSettings { AllowedDomains = [], DeniedDomains = [] });

        WebBrowsingSettings loaded = _fixture.Repository.LoadSettings();

        Assert.Empty(loaded.AllowedDomains);
        Assert.Empty(loaded.DeniedDomains);
    }

    [Fact]
    public void SaveSettings_ClearsDomainListsThatWerePreviouslyPopulated()
    {
        _fixture.Repository.SaveSettings(new WebBrowsingSettings { AllowedDomains = ["example.com"], DeniedDomains = ["bad.example.com"] });
        _fixture.Repository.SaveSettings(new WebBrowsingSettings { AllowedDomains = [], DeniedDomains = [] });

        WebBrowsingSettings loaded = _fixture.Repository.LoadSettings();

        Assert.Empty(loaded.AllowedDomains);
        Assert.Empty(loaded.DeniedDomains);
    }

    [Fact]
    public void SaveSettings_NormalisesDomainEntriesOnTheWayIn()
    {
        _fixture.Repository.SaveSettings(new WebBrowsingSettings
        {
            AllowedDomains = ["  Example.COM. ", "example.com", "", "   ", "*.Example.net"],
        });

        Assert.Equal(
            ["example.com", "*.example.net"],
            _fixture.Repository.LoadSettings().AllowedDomains.Select(r => r.Pattern));
    }

    [Fact]
    public void LoadSettings_AcceptsAHandEditedPlainTextDomainList()
    {
        // An operator editing the row by hand writes a comma list, not a JSON array.
        SetRow("allowedDomains", "Example.COM, *.sub.example.com;  another.test\r\nlast.test");

        Assert.Equal(
            ["example.com", "*.sub.example.com", "another.test", "last.test"],
            _fixture.Repository.LoadSettings().AllowedDomains.Select(r => r.Pattern));
    }

    [Fact]
    public void LoadSettings_AcceptsAHandEditedMalformedArrayAsPlainText()
    {
        SetRow("allowedDomains", "[example.com, other.test]");

        Assert.Equal(["example.com", "other.test"], _fixture.Repository.LoadSettings().AllowedDomains.Select(r => r.Pattern));
    }

    [Fact]
    public void LoadSettings_ReadsALegacyStringArrayAsEnabledRules()
    {
        // Older builds stored a bare string per entry; a string means an enabled rule.
        SetRow("allowedDomains", "[\"example.com\",\"*.sub.example.com\"]");

        IReadOnlyList<DomainRule> loaded = _fixture.Repository.LoadSettings().AllowedDomains;

        Assert.Equal(["example.com", "*.sub.example.com"], loaded.Select(r => r.Pattern));
        Assert.All(loaded, rule => Assert.True(rule.IsEnabled));
    }

    [Fact]
    public void SaveSettings_RoundTripsADisabledRule()
    {
        WebBrowsingSettings settings = new()
        {
            AllowedDomains = ["example.com", new DomainRule { Pattern = "parked.test", IsEnabled = false }],
            DeniedDomains = [new DomainRule { Pattern = "bad.example.com", IsEnabled = false }],
        };

        _fixture.Repository.SaveSettings(settings);
        WebBrowsingSettings loaded = _fixture.Repository.LoadSettings();

        Assert.Equal(
            [("example.com", true), ("parked.test", false)],
            loaded.AllowedDomains.Select(r => (r.Pattern, r.IsEnabled)));
        Assert.Equal(
            [("bad.example.com", false)],
            loaded.DeniedDomains.Select(r => (r.Pattern, r.IsEnabled)));
    }

    [Fact]
    public void LoadSettings_KeepsTheFirstOccurrenceOfAPatternIncludingItsEnabledState()
    {
        SetRow("allowedDomains",
            "[{\"pattern\":\"example.com\",\"isEnabled\":false},{\"pattern\":\"EXAMPLE.com\",\"isEnabled\":true}]");

        IReadOnlyList<DomainRule> loaded = _fixture.Repository.LoadSettings().AllowedDomains;

        DomainRule rule = Assert.Single(loaded);
        Assert.Equal("example.com", rule.Pattern);
        Assert.False(rule.IsEnabled);
    }

    [Theory]
    [InlineData("idleTimeoutMinutes", "99999", 240)]
    [InlineData("idleTimeoutMinutes", "-4", 1)]
    [InlineData("navigationTimeoutSeconds", "99999", 300)]
    [InlineData("navigationTimeoutSeconds", "1", 5)]
    [InlineData("maxTextChars", "99999999", 500_000)]
    [InlineData("maxTextChars", "1", 500)]
    [InlineData("maxScreenshotBytes", "999999999", 20_000_000)]
    [InlineData("maxScreenshotBytes", "10", 50_000)]
    public void LoadSettings_ClampsLimitsWrittenByHand(string key, string value, int expected)
    {
        SetRow(key, value);

        WebBrowsingSettings loaded = _fixture.Repository.LoadSettings();
        int actual = key switch
        {
            "idleTimeoutMinutes" => loaded.IdleTimeoutMinutes,
            "navigationTimeoutSeconds" => loaded.NavigationTimeoutSeconds,
            "maxTextChars" => loaded.MaxTextChars,
            _ => loaded.MaxScreenshotBytes,
        };

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("not-a-number", 10)]
    [InlineData("", 10)]
    [InlineData("12", 12)]
    public void LoadSettings_FallsBackToTheDefaultForAnUnreadableNumber(string value, int expected)
    {
        SetRow("idleTimeoutMinutes", value);

        Assert.Equal(expected, _fixture.Repository.LoadSettings().IdleTimeoutMinutes);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("true", true)]
    [InlineData("False", false)]
    [InlineData("maybe", true)]
    public void LoadSettings_ReadsBooleansTolerantly(string value, bool expected)
    {
        SetRow("headless", value);

        Assert.Equal(expected, _fixture.Repository.LoadSettings().Headless);
    }

    [Fact]
    public void LoadSettings_NormalisesAnUnknownEngineToChromium()
    {
        SetRow("browser", "safari");

        Assert.Equal(BrowserKinds.Chromium, _fixture.Repository.LoadSettings().Browser);
    }

    // ── Settings document ────────────────────────────────────────────────────

    [Fact]
    public void GetSettingsJson_ExposesTheScalarsAndTheBrowserInventory()
    {
        JsonObject doc = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();

        Assert.Equal("chromium", (string?)doc["browser"]);
        Assert.True((bool?)doc["headless"]);
        Assert.Equal(10, (int?)doc["idleTimeoutMinutes"]);
        Assert.Equal(30, (int?)doc["navigationTimeoutSeconds"]);
        Assert.True(doc.ContainsKey("allowedDomains"));
        Assert.True(doc.ContainsKey("deniedDomains"));
        Assert.True(doc.ContainsKey(WebBrowsingModule.BrowsersDirectoryProperty));

        // One row per launchable engine, whether or not it is installed, so the page always has
        // something to put its install/remove buttons beside.
        JsonArray browsers = doc[WebBrowsingModule.BrowsersProperty]!.AsArray();
        Assert.Equal(BrowserKinds.All.Length, browsers.Count);
        Assert.Equal(
            BrowserKinds.All.Select(e => e.ToLowerInvariant()),
            browsers.Select(row => (string?)row!["engine"]));
        Assert.All(browsers, row => Assert.NotNull(row!["status"]));
    }

    [Fact]
    public void ApplySettingsJson_RoundTripsTheScalarsAndDomainLists()
    {
        JsonObject doc = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();
        doc["browser"] = "firefox";
        doc["headless"] = false;
        doc["idleTimeoutMinutes"] = 22;
        doc["allowedDomains"] = new JsonArray("Example.COM", "*.Blog.Example.Net");
        doc["deniedDomains"] = new JsonArray("admin.example.com");
        doc["interactionToolsEnabled"] = true;

        SettingsJson.ApplySettingsJson(doc.ToJsonString());

        JsonObject again = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();
        Assert.Equal("firefox", (string?)again["browser"]);
        Assert.False((bool?)again["headless"]);
        Assert.Equal(22, (int?)again["idleTimeoutMinutes"]);
        Assert.True((bool?)again["interactionToolsEnabled"]);
        Assert.Equal(
            ["example.com", "*.blog.example.net"],
            again["allowedDomains"]!.AsArray().Select(rule => (string?)rule!["pattern"]));
        Assert.All(again["allowedDomains"]!.AsArray(), rule => Assert.True((bool?)rule!["isEnabled"]));
        Assert.Equal(
            ["admin.example.com"],
            again["deniedDomains"]!.AsArray().Select(rule => (string?)rule!["pattern"]));

        WebBrowsingSettings live = _fixture.Module.CurrentSettings();
        Assert.Equal("firefox", live.Browser);
        Assert.True(live.InteractionToolsEnabled);
    }

    [Fact]
    public void ApplySettingsJson_ImmediatelyReachesTheLiveSettings()
    {
        // The route guard reads CurrentSettings for every sub-resource; a save must not have to
        // wait out the cache before the next browse honours it.
        JsonObject doc = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();
        doc["allowedDomains"] = new JsonArray("example.com");
        SettingsJson.ApplySettingsJson(doc.ToJsonString());

        Assert.Equal(
            ["example.com"],
            _fixture.Module.CurrentSettings().AllowedDomains.Select(r => r.Pattern));
    }

    [Theory]
    [InlineData("idleTimeoutMinutes", 0)]
    [InlineData("idleTimeoutMinutes", 241)]
    [InlineData("navigationTimeoutSeconds", 4)]
    [InlineData("navigationTimeoutSeconds", 301)]
    [InlineData("maxTextChars", 499)]
    [InlineData("maxTextChars", 500_001)]
    [InlineData("maxScreenshotBytes", 49_999)]
    [InlineData("maxScreenshotBytes", 20_000_001)]
    public void ApplySettingsJson_RejectsValuesOutsideTheirRange(string property, int value)
    {
        JsonObject doc = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();
        doc[property] = value;

        Assert.ThrowsAny<ArgumentException>(() => SettingsJson.ApplySettingsJson(doc.ToJsonString()));
    }

    [Theory]
    [InlineData("safari")]
    [InlineData("edge")]
    [InlineData("")]
    public void ApplySettingsJson_RejectsAnEngineItCannotLaunch(string browser)
    {
        JsonObject doc = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();
        doc["browser"] = browser;

        ArgumentException ex = Assert.ThrowsAny<ArgumentException>(() => SettingsJson.ApplySettingsJson(doc.ToJsonString()));
        Assert.Contains("chromium", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("example.com:8080")]
    [InlineData("user@example.com")]
    [InlineData("example.com/path")]
    public void ApplySettingsJson_RejectsADomainRuleThatWouldMatchNothing(string pattern)
    {
        // A rule the matcher can never satisfy reads as "the list is working" while leaving every
        // host unbounded, so it has to be refused on save.
        JsonObject doc = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();
        doc["allowedDomains"] = new JsonArray(pattern);

        ArgumentException ex = Assert.ThrowsAny<ArgumentException>(() => SettingsJson.ApplySettingsJson(doc.ToJsonString()));
        Assert.Contains("not a domain", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ApplySettingsJson_RejectsADomainContainingASpace()
    {
        JsonObject doc = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();
        doc["deniedDomains"] = new JsonArray("exa mple.com");

        Assert.ThrowsAny<ArgumentException>(() => SettingsJson.ApplySettingsJson(doc.ToJsonString()));
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("*.example.com")]
    [InlineData("*")]
    [InlineData("192.168.1.7")]
    public void ApplySettingsJson_AcceptsTheDocumentedDomainForms(string pattern)
    {
        JsonObject doc = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();
        doc["allowedDomains"] = new JsonArray(pattern);

        SettingsJson.ApplySettingsJson(doc.ToJsonString());

        Assert.Equal([pattern], _fixture.Module.CurrentSettings().AllowedDomains.Select(r => r.Pattern));
    }

    [Fact]
    public void ApplySettingsJson_KeepsADisabledRuleDisabled()
    {
        JsonObject doc = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();
        doc["allowedDomains"] = new JsonArray(
            new JsonObject { ["pattern"] = "example.com", ["isEnabled"] = false });

        SettingsJson.ApplySettingsJson(doc.ToJsonString());

        DomainRule rule = Assert.Single(_fixture.Module.CurrentSettings().AllowedDomains);
        Assert.Equal("example.com", rule.Pattern);
        Assert.False(rule.IsEnabled);
    }

    [Fact]
    public void ApplySettingsJson_ReadsALegacyStringEntryAsAnEnabledRule()
    {
        JsonObject doc = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();
        doc["deniedDomains"] = new JsonArray("internal.example.com");

        SettingsJson.ApplySettingsJson(doc.ToJsonString());

        DomainRule rule = Assert.Single(_fixture.Module.CurrentSettings().DeniedDomains);
        Assert.Equal("internal.example.com", rule.Pattern);
        Assert.True(rule.IsEnabled);
    }

    [Fact]
    public void ApplySettingsJson_RejectsARelativeBrowserExecutablePath()
    {
        JsonObject doc = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();
        doc["browserExecutablePath"] = "chrome.exe";

        Assert.ThrowsAny<ArgumentException>(() => SettingsJson.ApplySettingsJson(doc.ToJsonString()));
    }

    [Fact]
    public void ApplySettingsJson_AcceptsABlankExecutablePathAndAFullOne()
    {
        JsonObject blank = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();
        blank["browserExecutablePath"] = "";
        SettingsJson.ApplySettingsJson(blank.ToJsonString());

        JsonObject full = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();
        full["browserExecutablePath"] = OperatingSystem.IsWindows() ? @"C:\browsers\chrome.exe" : "/usr/bin/chromium";
        SettingsJson.ApplySettingsJson(full.ToJsonString());

        Assert.NotEmpty(_fixture.Module.CurrentSettings().BrowserExecutablePath);
    }

    // ── Settings actions: the per-row browser buttons ────────────────────────

    [Fact]
    public void RunAction_RefusesAnUnknownAction()
    {
        ModuleSettingsResult result = ((IModuleSettingsActions)_fixture.Module).RunAction("bogus", null, []);

        Assert.False(result.Ok);
        Assert.Contains("Unknown action", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(WebBrowsingModule.InstallBrowserAction, "safari")]
    [InlineData(WebBrowsingModule.RemoveBrowserAction, "edge")]
    [InlineData(WebBrowsingModule.InstallBrowserAction, "")]
    public void RunAction_RefusesAnEngineItCannotLaunch(string actionId, string recordKey)
    {
        // The row key is untrusted input; anything but a launchable engine is refused before any
        // process is started, so no test here ever downloads or deletes a browser.
        ModuleSettingsResult result = ((IModuleSettingsActions)_fixture.Module).RunAction(actionId, null, [recordKey]);

        Assert.False(result.Ok);
        Assert.Contains("Choose which browser", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RunAction_TwoArgumentOverloadForwardsTheRowKey()
    {
        ModuleSettingsResult result = ((IModuleSettingsActions)_fixture.Module).RunAction(
            WebBrowsingModule.InstallBrowserAction, "not-an-engine");

        Assert.False(result.Ok);
        Assert.Contains("Choose which browser", result.Message, StringComparison.Ordinal);
    }

    // ── browse_browsers tool ─────────────────────────────────────────────────

    [Fact]
    public async Task BrowsersTool_NamesEachEngineAndTheFolderItUses()
    {
        await using BrowserSessionManager manager = new(() => _fixture.Module.CurrentSettings());
        WebBrowsingTools tools = new(
            manager,
            _fixture.Repository,
            new McpSessionInfo("session-browsers", "127.0.0.1"),
            new NoopActivityLog(),
            _fixture.Context.DataDirectory);

        string output = await tools.BrowsersAsync();

        Assert.StartsWith("Browser folder: ", output, StringComparison.Ordinal);
        Assert.Contains(BrowserInstaller.BrowsersDirectory, output, StringComparison.Ordinal);
        foreach (string engine in BrowserKinds.All)
            Assert.Contains($"- {engine}: ", output, StringComparison.Ordinal);
    }

    // ── Page rendering and failure text ──────────────────────────────────────

    [Fact]
    public void PageSnapshot_DescribesWhatTheModelNeedsToDecideWhatToDoNext()
    {
        PageSnapshot snapshot = new()
        {
            Url = "https://example.com/a",
            Title = "Example",
            StatusCode = 200,
            Text = "Body text.",
            Links = [new PageLink("https://example.com/b", "Next"), new PageLink("https://example.com/c", "")],
            BlockedCount = 3,
        };

        string described = snapshot.Describe(includeLinks: true);

        Assert.Contains("URL: https://example.com/a", described, StringComparison.Ordinal);
        Assert.Contains("Title: Example", described, StringComparison.Ordinal);
        Assert.Contains("Status: 200", described, StringComparison.Ordinal);
        Assert.Contains("Blocked requests: 3", described, StringComparison.Ordinal);
        Assert.Contains("- Next -> https://example.com/b", described, StringComparison.Ordinal);
        Assert.Contains("- (no text) -> https://example.com/c", described, StringComparison.Ordinal);
        Assert.EndsWith("Body text.", described, StringComparison.Ordinal);
    }

    [Fact]
    public void PageSnapshot_OmitsTheLinesThatHaveNothingToShow()
    {
        PageSnapshot snapshot = new() { Url = "https://example.com/", Title = "  ", Text = "x" };

        string described = snapshot.Describe(includeLinks: true);

        Assert.Contains("Title: (no title)", described, StringComparison.Ordinal);
        Assert.DoesNotContain("Status:", described, StringComparison.Ordinal);
        Assert.DoesNotContain("Blocked requests:", described, StringComparison.Ordinal);
        Assert.DoesNotContain("Links:", described, StringComparison.Ordinal);
    }

    [Fact]
    public void PageSnapshot_KeepsLinksOutOfTheTextWhenTheyWereNotAskedFor()
    {
        PageSnapshot snapshot = new()
        {
            Url = "https://example.com/",
            Title = "t",
            Text = "x",
            Links = [new PageLink("https://example.com/b", "Next")],
        };

        Assert.DoesNotContain("Links:", snapshot.Describe(includeLinks: false), StringComparison.Ordinal);
    }

    [Fact]
    public void DescribeFailure_TurnsAModuleRefusalIntoASentenceTheModelCanActOn()
    {
        string text = WebBrowsingTools.DescribeFailure(new WebBrowsingException("'x' is on the module's denied host list."));

        Assert.Equal("Web browsing: 'x' is on the module's denied host list.", text);
    }

    [Fact]
    public void DescribeFailure_ReportsALostDatabaseWithoutLeakingTheStack()
    {
        string text = WebBrowsingTools.DescribeFailure(new IOException("the database file is locked"));

        Assert.Contains("could not reach its own storage", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("at Kaeo", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IOException", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DescribeFailure_ReportsAClientGoneAway()
    {
        Assert.Contains(
            "client went away",
            WebBrowsingTools.DescribeFailure(new OperationCanceledException("cancelled")),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DescribeFailure_KeepsOnlyTheFirstLineOfAnUnexpectedError()
    {
        string text = WebBrowsingTools.DescribeFailure(new InvalidOperationException("boom\nat Secret.Stack.Frame()"));

        Assert.Equal("Web browsing failed: boom", text);
    }

    [Theory]
    [InlineData(0, "0 bytes")]
    [InlineData(999, "999 bytes")]
    [InlineData(1000, "1 kB")]
    [InlineData(1500, "1.5 kB")]
    [InlineData(2_000_000, "2 MB")]
    public void FormatBytes_IsReadableOnTheSettingsPage(long bytes, string expected)
    {
        Assert.Equal(expected, WebBrowsingTools.FormatBytes(bytes));
    }

    // ── Plumbing ─────────────────────────────────────────────────────────────

    private void SetRow(string key, string value) =>
        _fixture.Gateway.Execute(
            "INSERT INTO mcp_web_browsing_settings (key, value) VALUES ($k, $v) "
            + "ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
            command =>
            {
                var k = command.CreateParameter();
                k.ParameterName = "$k";
                k.Value = key;
                command.Parameters.Add(k);

                var v = command.CreateParameter();
                v.ParameterName = "$v";
                v.Value = value;
                command.Parameters.Add(v);
            });

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"kaeo-web-browsing-{Guid.NewGuid():N}");

        public Fixture()
        {
            Directory.CreateDirectory(_directory);
            Database = new AppDatabase(new LoggingSettings
            {
                ApplicationDatabasePath = Path.Combine(_directory, "app.db"),
            });
            Gateway = new ModuleDatabaseGateway(Database);
            Context = new ModuleContext(
                Gateway,
                new FakeSecrets(),
                new HostInfo("localhost", 11434, apiExplorerEnabled: false, openApiSpecUrl: null),
                new NoopActivityLog(),
                _directory);
            Module = new WebBrowsingModule();
            Module.Initialize(Context);
        }

        public AppDatabase Database { get; }
        public ModuleDatabaseGateway Gateway { get; }
        public ModuleContext Context { get; }
        public WebBrowsingModule Module { get; }
        public WebBrowsingRepository Repository => Module.Repository;

        public void Dispose()
        {
            Database.Dispose();
            try { Directory.Delete(_directory, recursive: true); }
            catch (IOException) { }
        }
    }

    private sealed class FakeSecrets : ISecretProvider
    {
        public IReadOnlyList<string> ListCredentialNames() => [];
        public string? ResolveSecret(string credentialName) => null;
        public CredentialMaterial? ResolveCredential(string credentialName) => null;
    }

    private sealed class NoopActivityLog : IMcpActivityLog
    {
        public void Write(McpActivityEntry entry) { }
    }
}
