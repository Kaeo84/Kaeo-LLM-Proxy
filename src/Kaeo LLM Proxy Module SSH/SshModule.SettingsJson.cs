using System.Text.Json.Nodes;
using Kaeo.LlmProxy.Core.Modules;

namespace Kaeo.LlmProxy.Module.Ssh;

/// <summary>
/// JSON settings surface for the web dashboard, over the same persisted settings the WinForms config
/// page edits: the <c>mcp_ssh_settings</c> toggles and limits plus the stored connections in
/// <c>mcp_ssh_connections</c>.
/// </summary>
/// <remarks>
/// Credentials are referenced by name only — the secret stays in the host's central store, which is
/// why a connection can be shown and edited here without any secret crossing the wire. An absent
/// <c>connections</c> property means "this save does not touch the connection table".
/// </remarks>
public sealed partial class SshModule : IModuleSettingsJson
{
    internal const string ConnectionsProperty = "connections";

    string IModuleSettingsJson.GetSettingsJson()
    {
        JsonObject doc = ModuleSettingsJson.SerializeObject(Repository.LoadSettings());

        doc[ConnectionsProperty] = new JsonArray(Repository.LoadConnections()
            .Select(c => (JsonNode)new JsonObject
            {
                ["name"] = c.Name,
                ["host"] = c.Host,
                ["port"] = c.Port,
                ["username"] = c.Username,
                ["credentialName"] = c.CredentialName,
                ["idleTimeoutSeconds"] = c.IdleTimeoutSeconds,
            })
            .ToArray());

        return ModuleSettingsJson.ToJson(doc);
    }

    void IModuleSettingsJson.ApplySettingsJson(string json)
    {
        SshSettings settings = ModuleSettingsJson.Deserialize<SshSettings>(json);

        ModuleSettingsJson.RequireRange(settings.DefaultIdleTimeoutSeconds, 0, 86_400, nameof(settings.DefaultIdleTimeoutSeconds));
        ModuleSettingsJson.RequireRange(settings.CommandTimeoutSeconds, 5, 3_600, nameof(settings.CommandTimeoutSeconds));
        ModuleSettingsJson.RequireRange(settings.MaxOutputChars, 1_000, 200_000, nameof(settings.MaxOutputChars));
        ModuleSettingsJson.RequireDefinedEnum(settings.McpLogLevel, nameof(settings.McpLogLevel));
        ModuleSettingsJson.RequireDefinedEnum(settings.CommandPolicy, nameof(settings.CommandPolicy));
        settings.AllowedCommands ??= SshCommandGuard.DefaultAllowedCommands;

        Repository.SaveSettings(settings);

        List<ConnectionDto>? stored = ModuleSettingsJson.ReadCollection<ConnectionDto>(json, ConnectionsProperty);
        if (stored is not null)
        {
            List<SshStoredConnection> parsed = [];
            foreach (ConnectionDto c in stored)
            {
                string name = (c.Name ?? string.Empty).Trim();
                if (name.Length == 0) continue;

                string host = (c.Host ?? string.Empty).Trim();
                if (host.Length == 0)
                    throw new ArgumentException($"Connection '{name}' needs a host.");
                if (c.Port < 1 || c.Port > 65_535)
                    throw new ArgumentException($"Connection '{name}' has a port outside 1-65535.");

                string username = (c.Username ?? string.Empty).Trim();
                if (username.Length == 0)
                    throw new ArgumentException($"Connection '{name}' needs a username.");

                if (c.IdleTimeoutSeconds < 0 || c.IdleTimeoutSeconds > 86_400)
                    throw new ArgumentException($"Connection '{name}' has an idle timeout outside 0-86400.");

                parsed.Add(new SshStoredConnection
                {
                    Name = name,
                    Host = host,
                    Port = c.Port == 0 ? 22 : c.Port,
                    Username = username,
                    CredentialName = string.IsNullOrWhiteSpace(c.CredentialName) ? null : c.CredentialName.Trim(),
                    IdleTimeoutSeconds = c.IdleTimeoutSeconds,
                });
            }
            Repository.ReplaceConnections(parsed);
        }
    }

    private sealed class ConnectionDto
    {
        public string? Name { get; set; }
        public string? Host { get; set; }
        public int Port { get; set; }
        public string? Username { get; set; }
        public string? CredentialName { get; set; }
        public int IdleTimeoutSeconds { get; set; }
    }
}