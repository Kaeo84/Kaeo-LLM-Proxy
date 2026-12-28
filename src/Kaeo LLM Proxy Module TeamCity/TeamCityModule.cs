using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Module.TeamCity.Core;

namespace Kaeo.LlmProxy.Module.TeamCity;

/// <summary>
/// The TeamCity sub-module entry point discovered by the host via <see cref="IKaeoModule"/>.
/// Contributes the <c>ci_*</c> tools to the host's built-in MCP server and keeps its configuration
/// in the shared application database.
/// </summary>
/// <remarks>
/// The module owns no background loop: every call is a request/response against the TeamCity REST
/// API, so it implements only <see cref="IMcpToolModule"/> and not <see cref="IRunnableModule"/>.
/// </remarks>
public sealed partial class TeamCityModule : IKaeoModule, IMcpToolModule
{
    public const string Version = "1.0.0";

    private ModuleContext? _context;
    private TeamCityRepository? _repository;
    private TeamCityService? _service;

    public string Id => "kaeo.teamcity";

    public string Name => "TeamCity";

    // The assembly version carries the CI build number; Version is only the floor for an unstamped DLL.
    string IKaeoModule.Version => ModuleVersion.Of<TeamCityModule>(Version);

    public string Description =>
        "TeamCity CI tools (ci_status/ci_builds/ci_build/ci_wait/ci_queue/ci_log/ci_artifacts/ci_trigger) "
        + "for the built-in MCP server, so a model can watch a build, read its log and pull back the "
        + "artifact and application log files it published. ci_provision, ci_update and the other write "
        + "tools create and edit build configurations when \"Allow changing configuration\" is switched on.";

    internal TeamCityRepository Repository =>
        _repository ?? throw new InvalidOperationException("Module not initialized.");

    internal TeamCityService Service =>
        _service ?? throw new InvalidOperationException("Module not initialized.");

    internal ISecretProvider Secrets =>
        _context?.Secrets ?? throw new InvalidOperationException("Module not initialized.");

    public void Initialize(ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;

        _repository = new TeamCityRepository(context.Database);

        // A sharing violation (another instance holds the database) must not crash module
        // discovery. Log and continue; the tools report a friendly error per call until the
        // database becomes available again.
        try
        {
            context.Database.ExecuteSchemaScript(SchemaScript);
        }
        catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
        {
            Serilog.Log.Warning(ex, "TeamCity module could not initialize its database schema; it will retry on demand.");
        }

        _service = new TeamCityService(_repository, context.Secrets);
    }

    /// <summary>
    /// Tool targets for the host's MCP server; enablement and configuration are read live per call.
    /// </summary>
    public IReadOnlyList<object> CreateMcpToolTargets(McpSessionInfo session) =>
        [new Mcp.TeamCityTools(Service, Repository)];

    /// <summary>
    /// Baseline schema for the module's tables, applied during initialization. Idempotent:
    /// safe to run on every startup.
    /// </summary>
    private const string SchemaScript = """
-- Kaeo LLM Proxy Module TeamCity baseline schema.
-- Idempotent: safe to run on every startup.

-- Key/value settings for the TeamCity feature (server, credential reference, project,
-- tool toggles, timeouts, log limits).
CREATE TABLE IF NOT EXISTS mcp_teamcity_settings (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

-- Build types the module may address, so a model can say a build by name.
-- id is TeamCity's own immutable buildType id and is therefore the row key.
CREATE TABLE IF NOT EXISTS mcp_teamcity_build_types (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    project TEXT NOT NULL DEFAULT ''
);
""";
}
