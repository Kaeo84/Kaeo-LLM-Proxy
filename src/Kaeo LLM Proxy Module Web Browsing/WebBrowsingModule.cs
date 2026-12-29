using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Module.WebBrowsing.Core;

namespace Kaeo.LlmProxy.Module.WebBrowsing;

/// <summary>
/// The Web Browsing sub-module entry point discovered by the host via <see cref="IKaeoModule"/>.
/// Contributes the <c>browse_*</c> tools to the host's built-in MCP server and keeps its
/// configuration in the shared application database.
/// </summary>
/// <remarks>
/// The module owns no listener and no polling loop: a browser context exists only while a model is
/// actually driving it, and <see cref="BrowserSessionManager"/> closes the ones that go quiet.
/// Settings are read through a short-lived cache because the per-request route guard runs for every
/// image, script and stylesheet a page pulls in — hitting SQLite for each of those would make
/// browsing slower than the sites it visits.
/// </remarks>
public sealed partial class WebBrowsingModule : IKaeoModule, IMcpToolModule
{
    public const string Version = "1.0.0";

    /// <summary>How long a cached settings read stays good, so a page edit reaches the next call.</summary>
    private static readonly TimeSpan SettingsTtl = TimeSpan.FromSeconds(2);

    private ModuleContext? _context;
    private WebBrowsingRepository? _repository;
    private BrowserSessionManager? _sessions;
    private WebBrowsingSettings? _cachedSettings;
    private DateTime _cachedAtUtc;

    public string Id => "kaeo.web-browsing";

    public string Name => "Web Browsing";

    // The assembly version carries the CI build number; Version is only the floor for an unstamped DLL.
    string IKaeoModule.Version => ModuleVersion.Of<WebBrowsingModule>(Version);

    public string Description =>
        "Playwright web browsing tools (browse/browse_read/browse_links/browse_click/browse_fill/"
        + "browse_screenshot/browse_close) for the built-in MCP server, so a model can read a real "
        + "page and report what it found.";

    internal WebBrowsingRepository Repository =>
        _repository ?? throw new InvalidOperationException("Module not initialized.");

    internal BrowserSessionManager Sessions =>
        _sessions ?? throw new InvalidOperationException("Module not initialized.");

    internal ISecretProvider Secrets =>
        _context?.Secrets ?? throw new InvalidOperationException("Module not initialized.");

    public void Initialize(ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;

        _repository = new WebBrowsingRepository(context.Database);

        // A sharing violation (another instance holds the database) must not crash module
        // discovery. Log and continue; the tools report a friendly error per call until the
        // database becomes available again.
        try
        {
            context.Database.ExecuteSchemaScript(SchemaScript);
        }
        catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
        {
            Serilog.Log.Warning(ex, "Web Browsing module could not initialize its database schema; it will retry on demand.");
        }

        // Point Playwright's browser downloads at the proxy's data directory when nothing has
        // already chosen a location, so installs survive container restarts and land where the
        // operator expects them. A failure here only changes where browsers go, so it must not
        // stop the module from loading.
        try
        {
            BrowserInstaller.ApplyDataDirectoryDefault(context.DataDirectory);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Web Browsing module could not set its browser download location; using Playwright's default.");
        }

        _sessions = new BrowserSessionManager(CurrentSettings);
    }

    /// <summary>
    /// The live configuration, briefly cached. A settings save is seen within
    /// <see cref="SettingsTtl"/> without a restart, which is what the settings page promises.
    /// </summary>
    internal WebBrowsingSettings CurrentSettings()
    {
        WebBrowsingRepository repository = Repository;

        WebBrowsingSettings? cached = _cachedSettings;
        if (cached is not null && DateTime.UtcNow - _cachedAtUtc < SettingsTtl) return cached;

        WebBrowsingSettings settings;
        try
        {
            settings = repository.LoadSettings();
        }
        catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
        {
            // The database is busy. Serve the last known configuration rather than failing the
            // call; the guard is only as good as the settings it has, and the defaults are the
            // safe ones.
            Serilog.Log.Warning(ex, "Web Browsing module could not read its settings; reusing the last known values.");
            settings = cached ?? WebBrowsingSettings.Default();
        }

        _cachedSettings = settings;
        _cachedAtUtc = DateTime.UtcNow;
        return settings;
    }

    /// <summary>
    /// Tool targets for the host's MCP server; enablement and configuration are read live per call.
    /// </summary>
    public IReadOnlyList<object> CreateMcpToolTargets(McpSessionInfo session) =>
        [new Mcp.WebBrowsingTools(Sessions, Repository, session, _context!.ActivityLog, _context.DataDirectory)];

    /// <summary>
    /// Baseline schema for the module's tables, applied during initialization. Idempotent:
    /// safe to run on every startup.
    /// </summary>
    private const string SchemaScript = """
-- Kaeo LLM Proxy Module Web Browsing baseline schema.
-- Idempotent: safe to run on every startup.

-- Key/value settings for the Web Browsing feature (engine, headless, tool toggles, size limits,
-- and the domain allow/deny lists that bound what the browser may visit).
CREATE TABLE IF NOT EXISTS mcp_web_browsing_settings (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);
""";
}
