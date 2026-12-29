namespace Kaeo.LlmProxy.Web;

/// <summary>Write-only credential payload. Secrets are accepted but never returned by any GET.</summary>
internal sealed class CredentialWrite
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Username { get; set; }
    public string? Secret { get; set; }
    public string? PrivateKey { get; set; }
    public string? Certificate { get; set; }
}

/// <summary>Module enable/disable request body.</summary>
internal sealed class ModuleToggle
{
    public bool Enabled { get; set; }
}

/// <summary>
/// Optional body for the Modules folder scan. A null or blank directory scans the folder set in
/// Settings (falling back to <c>KAEO_MODULE_SEED_DIRECTORY</c>); supplying one scans that folder
/// once without changing the configured value.
/// </summary>
internal sealed class ModuleScanRequest
{
    public string? Directory { get; set; }
}

/// <summary>
/// Instruction set create/update payload for the Instructions tab. Name and Instructions are
/// required; Description is optional. On update the route's {name} identifies the set and the
/// payload's Name may rename it.
/// </summary>
internal sealed class InstructionSetWrite
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Instructions { get; set; } = "";
}

/// <summary>
/// Partial settings update. Only non-null fields are applied; everything else is left untouched.
/// Deliberately excludes passphrase, credentials, and other secret material.
/// </summary>
internal sealed class SettingsUpdate
{
    public int? ListenPort { get; set; }
    public string? ListenAddress { get; set; }
    public bool? AutoStartProxy { get; set; }
    public int? MaxConcurrentRequests { get; set; }
    public long? MaxRequestBodyBytes { get; set; }
    public int? MaxLogEntries { get; set; }
    public bool? EnableCors { get; set; }
    public bool? CollectRequestDetails { get; set; }
    public bool? CollectResponseDetails { get; set; }
    public bool? DebugMode { get; set; }
    public bool? HideHeartbeatLogs { get; set; }
    public bool? EnableSseKeepAlive { get; set; }
    public int? SseKeepAliveIntervalSeconds { get; set; }
    public int? HeartbeatIntervalSeconds { get; set; }
    public bool? EnableModelAutoDiscovery { get; set; }
    public int? ModelAutoDiscoveryIntervalSeconds { get; set; }
    public int? ModelAutoDiscoveryOfflineMinutes { get; set; }
    public bool? EnablePerformanceSampling { get; set; }
    public bool? EnableApiExplorer { get; set; }
    public bool? EnableRegistrationApiSpec { get; set; }
    public bool? AllowMultipleInstances { get; set; }
    public bool? StartWithDashboardOpen { get; set; }
    public bool? RunAsAdministrator { get; set; }
    public bool? UseIrTranslation { get; set; }
    public int? CompactionFallbackContextTokens { get; set; }
    public int? MaxConcurrentCompactions { get; set; }
    public int? CompactionTargetTokens { get; set; }

    /// <summary>Empty string clears the selection ("none"); null leaves it untouched.</summary>
    public string? CopilotCompactionModelName { get; set; }

    public bool? EnableCopilotCompactionRouting { get; set; }

    /// <summary>Empty string clears the selection ("none"); null leaves it untouched.</summary>
    public string? CompactionInstructionSetName { get; set; }

    public int? ModelDiscoveryTimeoutSeconds { get; set; }

    /// <summary>
    /// Free-form deployment labels shown on the Build card. Any value is accepted, including an
    /// empty string, which clears the label; null leaves it untouched.
    /// </summary>
    public string? TeamCityVersion { get; set; }

    /// <summary>See <see cref="TeamCityVersion"/>.</summary>
    public string? OctopusVersion { get; set; }

    /// <summary>
    /// When true, the upstream-bound request carries <c>stream_options.include_usage: true</c>.
    /// </summary>
    public bool? EnableIncludeUsage { get; set; }

    /// <summary>
    /// Category names (<see cref="NonProxiedCategory"/>) to capture. Null leaves the set
    /// untouched; an empty list disables every category.
    /// </summary>
    public List<string>? CollectNonProxiedCategories { get; set; }

    /// <summary>
    /// Folder scanned for modules on startup and on demand. Empty string clears it; null leaves it
    /// untouched.
    /// </summary>
    public string? ModuleDirectory { get; set; }

    public WebDashboardUpdate? WebDashboard { get; set; }
    public ProxySecurityUpdate? ProxySecurity { get; set; }
    public LoggingUpdate? Logging { get; set; }
}

/// <summary>
/// Logging retention limits carried by the Settings tab, mirroring the Windows GUI's Logging
/// group. Both take effect immediately on the in-memory statistics services as well as on disk.
/// </summary>
internal sealed class LoggingUpdate
{
    /// <summary>Hours of request history to retain in the database; 0 keeps everything.</summary>
    public int? LogRetentionHours { get; set; }

    /// <summary>How many of the most recent log entries keep their captured request/response bodies.</summary>
    public int? MaxLogEntriesWithBodies { get; set; }

    /// <summary>Serilog floor for the application log. One of <see cref="LoggingSettings.LevelNames"/>.</summary>
    public string? MinimumLevel { get; set; }

    /// <summary>Serilog floor for heartbeat-failure lines, which have their own threshold.</summary>
    public string? HeartbeatMinimumLevel { get; set; }

    /// <summary>Size in MB at which the rolling application log rolls. 1–1000.</summary>
    public int? AppLogFileSizeLimitMb { get; set; }

    /// <summary>Number of rolled application-log files to retain. 1–999.</summary>
    public int? AppLogRetainedFileCount { get; set; }

    /// <summary>
    /// Root directory for text log files. Blank restores the default under the data directory.
    /// Takes effect after a restart (the logger is built at startup). Null leaves it untouched.
    /// </summary>
    public string? LogDirectory { get; set; }

    /// <summary>
    /// Full path of the SQLite application database file. Blank restores the default under the
    /// data directory. Takes effect after a restart (the database is opened at startup). Null
    /// leaves it untouched.
    /// </summary>
    public string? ApplicationDatabasePath { get; set; }
}

/// <summary>
/// Request body for the Edit Model dialog's upstream probes (fetch-models / model-info).
/// </summary>
internal sealed class UpstreamFetchWrite
{
    public string? UpstreamUrl { get; set; }

    /// <summary>Optional credential whose secret authenticates the probe against the upstream.</summary>
    public string? CredentialName { get; set; }

    /// <summary>Required for model-info only.</summary>
    public string? ModelId { get; set; }
}

/// <summary>
/// Partial MCP-server settings update for PUT /api/mcp/settings. Only non-null fields are
/// applied; the server's run state is preserved across the change.
/// </summary>
internal sealed class McpSettingsUpdate
{
    public bool? Enabled { get; set; }
    public string? ListenAddress { get; set; }
    public int? ListenPort { get; set; }
    public bool? EnableApiExplorer { get; set; }

    public bool? CollectRequestDetails { get; set; }
    public bool? CollectResponseDetails { get; set; }
}

/// <summary>Partial web-dashboard settings update. The certificate password is write-only.</summary>
internal sealed class WebDashboardUpdate
{
    public bool? Enabled { get; set; }
    public int? Port { get; set; }
    public string? ListenAddress { get; set; }
    public bool? RequireLogin { get; set; }
    public string? Scheme { get; set; }

    /// <summary>
    /// Name of a stored credential holding the HTTPS certificate. Preferred over
    /// <see cref="CertificatePath"/>; sending an empty string clears it.
    /// </summary>
    public string? CertificateCredentialName { get; set; }

    public string? CertificatePath { get; set; }
    public string? CertificatePassword { get; set; }
}

/// <summary>Partial proxy-security settings update.</summary>
internal sealed class ProxySecurityUpdate
{
    public bool? RequireApiKey { get; set; }

    /// <summary>Longest lifetime, in days, a user may ask for when minting their own key.</summary>
    public int? MaxSelfIssuedKeyDays { get; set; }

    /// <summary>Days an API key may go unused before it is pruned; 0 keeps keys forever.</summary>
    public int? UnusedKeyRetentionDays { get; set; }
}

/// <summary>
/// Self-service profile update from the Profile dialog. Deliberately carries nothing but name and
/// email: the dashboard username is immutable, and roles and access grants belong to an
/// administrator, so a crafted body cannot even attempt to widen the caller's own access.
/// </summary>
internal sealed class ProfileWrite
{
    public string? Name { get; set; }
    public string? Email { get; set; }
}

/// <summary>
/// Self-service password change. The current password is verified before the new one is applied,
/// and <see cref="ConfirmPassword"/> must match <see cref="NewPassword"/> exactly.
/// </summary>
internal sealed class PasswordChangeWrite
{
    public string? CurrentPassword { get; set; }
    public string? NewPassword { get; set; }
    public string? ConfirmPassword { get; set; }
}

/// <summary>
/// Key minted from the Profile dialog. The owner is always the signed-in user, so unlike the
/// administrator payload there is no user id; <see cref="Days"/> is clamped to the configured
/// maximum rather than being honoured verbatim.
/// </summary>
internal sealed class OwnKeyWrite
{
    public string? Label { get; set; }

    /// <summary>Requested lifetime in days. Null asks for the configured maximum.</summary>
    public int? Days { get; set; }
}

/// <summary>Proxy user create/update payload. Null fields on update are left untouched.</summary>
internal sealed class UserWrite
{
    public string? Name { get; set; }
    public string? Email { get; set; }
    public bool? IsEnabled { get; set; }
    public bool? DashboardLoginEnabled { get; set; }
    public string? DashboardUsername { get; set; }
    public string? DashboardPassword { get; set; }

    /// <summary>Legacy single-role field; still accepted so older clients keep working.</summary>
    public string? DashboardRole { get; set; }

    /// <summary>Every role the user holds. Replaces <see cref="DashboardRole"/> when supplied.</summary>
    public List<string>? DashboardRoles { get; set; }

    /// <summary>Models this user may call with any of their keys. Null leaves the list untouched.</summary>
    public List<string>? AllowedModels { get; set; }

    /// <summary>Whether this user may use the MCP server. Null leaves the grant untouched.</summary>
    public bool? McpAccess { get; set; }

    /// <summary>
    /// Which MCP modules this user may reach, identified by module registry id (or name when the
    /// module reports no id). An empty list means every module; null leaves the list untouched.
    /// </summary>
    public List<string>? AllowedMcpModules { get; set; }
}

internal sealed class DashboardLoginWrite
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

/// <summary>First-run setup payload: creates the initial administrator dashboard account.</summary>
internal sealed class DashboardSetupWrite
{
    public string Name { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

/// <summary>
/// API key create/update payload. On create the server generates the key material; on update only
/// the label is mutable. Model and MCP access belong to the user, not the key, so every key a user
/// holds inherits their grants.
/// </summary>
internal sealed class KeyWrite
{
    public string? Label { get; set; }

    /// <summary>
    /// Lifetime in days for an administrator-created key. Null (the default) creates a key that
    /// never expires — administrators are not bound by the self-service maximum.
    /// </summary>
    public int? Days { get; set; }
}

/// <summary>
/// Test Console prompt. Sampling values are optional: when omitted the model's own configuration
/// is left to the upstream, and a model configured to defer to the provider ignores them anyway.
/// </summary>
internal sealed class TestChatWrite
{
    public string? Model { get; set; }
    public string? Prompt { get; set; }
    public string? System { get; set; }
    public double? Temperature { get; set; }
    public double? RepeatPenalty { get; set; }
}

/// <summary>
/// One live or recently completed streaming response. The rolling tail text is only populated by
/// <c>/api/streams/detail</c>; it stays null (and is therefore omitted from the JSON) in the list
/// response so a 2-second poll does not ship up to 64 KB per stream.
/// </summary>
internal sealed class StreamView
{
    public string RequestId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;

    /// <summary>The user who owns the API key that authenticated the stream, when attributed.</summary>
    public int? UserId { get; set; }

    /// <summary>
    /// Display name for the stream's owner: the local part of the owner's email address, matching
    /// the Requestor column of the Requests table. Null when the stream is unattributed or the
    /// owner has no email. Resolved at read time, never stored.
    /// </summary>
    public string? Requestor { get; set; }

    public DateTime StartedUtc { get; set; }
    public DateTime LastUpstreamActivityUtc { get; set; }
    public DateTime LastClientActivityUtc { get; set; }
    public long UpstreamBytes { get; set; }
    public long ClientBytes { get; set; }
    public long KeepAliveFrames { get; set; }
    public int FrameCount { get; set; }
    public bool IsLive { get; set; }
    public DateTime? EndedUtc { get; set; }
    public string? RawUpstreamText { get; set; }
    public string? ForwardedText { get; set; }
}