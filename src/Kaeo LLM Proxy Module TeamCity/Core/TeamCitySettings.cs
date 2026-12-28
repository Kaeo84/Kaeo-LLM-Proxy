using System.Text.Json.Serialization;

namespace Kaeo.LlmProxy.Module.TeamCity.Core;

/// <summary>
/// The TeamCity module's persisted configuration, held as key/value rows in
/// <c>mcp_teamcity_settings</c>. Read fresh before every tool call so a change on the settings
/// page takes effect on the next call without a restart.
/// </summary>
/// <remarks>
/// The access token is never part of this record — only the <see cref="CredentialName"/> of the
/// credential store entry that holds it.
/// </remarks>
public sealed class TeamCitySettings
{
    /// <summary>Base URL of the TeamCity server, e.g. <c>https://ci.example.com</c>.</summary>
    public string ServerUrl { get; set; } = string.Empty;

    /// <summary>Credential store entry holding the TeamCity access token. Null means unconfigured.</summary>
    public string? CredentialName { get; set; }

    /// <summary>Default TeamCity project id used when a call omits one.</summary>
    public string Project { get; set; } = string.Empty;

    /// <summary>Expose the read-only status tools to MCP clients.</summary>
    public bool StatusToolEnabled { get; set; } = true;

    /// <summary>
    /// Expose <c>ci_trigger</c>. Off by default: starting a build is a side effect on shared
    /// infrastructure, so it has to be switched on deliberately.
    /// </summary>
    public bool TriggerToolEnabled { get; set; }

    /// <summary>
    /// Expose the configuration tools (<c>ci_provision</c>, <c>ci_project_create</c> and the rest).
    /// Off by default: these create and change build configuration on shared infrastructure, which
    /// is a larger footprint than starting a build.
    /// </summary>
    public bool ProvisioningToolEnabled { get; set; }

    /// <summary>Timeout for a single REST request.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Ceiling <c>ci_wait</c> may block for, whatever the caller asks for.</summary>
    public int MaxWaitSeconds { get; set; } = 900;

    /// <summary>Largest log tail <c>ci_log</c> will return.</summary>
    public int MaxLogBytes { get; set; } = 200_000;

    /// <summary>How many trailing log lines <c>ci_log</c> reads before the byte cap is applied.</summary>
    public int LogTailLines { get; set; } = 500;

    /// <summary>
    /// Hard ceiling on the bytes of a single artifact file <c>ci_artifacts</c> will read. Artifact
    /// content is arbitrary build output, so it is capped independently of the log limit — a build
    /// that publishes a whole database as an artifact must not be able to pull it into a response.
    /// </summary>
    public int MaxArtifactBytes { get; set; } = 200_000;

    /// <summary>
    /// Build types the module is allowed to talk about. Empty means every build in <see cref="Project"/>.
    /// Held in its own table and added to the settings document explicitly, so it is never written
    /// by the scalar save path.
    /// </summary>
    [JsonIgnore]
    public List<TeamCityBuildTypeConfig> BuildTypes { get; set; } = [];

    public static TeamCitySettings Default() => new();
}

/// <summary>
/// One known build type. The <see cref="Id"/> is TeamCity's own immutable buildType id, which is
/// why it is the row key and cannot be edited after the row is created.
/// </summary>
public sealed class TeamCityBuildTypeConfig
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>Optional owning project id; informational, and the scope a name is resolved within.</summary>
    public string Project { get; set; } = string.Empty;
}
