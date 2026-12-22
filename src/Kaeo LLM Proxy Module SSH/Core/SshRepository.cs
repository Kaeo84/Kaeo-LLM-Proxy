using Kaeo.LlmProxy.Core.Modules;
using System.Data.Common;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Serilog;
using System.ComponentModel;
using ModelContextProtocol.Server;
using Renci.SshNet.Common;

namespace Kaeo.LlmProxy.Module.Ssh;

/// <summary>
/// Loads and persists the SSH module's stored connections and feature settings through the
/// shared application database gateway. Settings live in the <c>mcp_ssh_settings</c> key/value
/// table; named connections in <c>mcp_ssh_connections</c>.
/// </summary>
internal sealed class SshRepository(IModuleDatabase database)
{
    private const string ConnectEnabledKey = "connect_enabled";
    private const string ExecEnabledKey = "exec_enabled";
    private const string DisconnectEnabledKey = "disconnect_enabled";
    private const string ListEnabledKey = "list_enabled";
    private const string DefaultIdleTimeoutKey = "default_idle_timeout_seconds";
    private const string CommandTimeoutKey = "command_timeout_seconds";
    private const string MaxOutputCharsKey = "max_output_chars";
    private const string McpLogLevelKey = "mcp_log_level";
    private const string CommandPolicyKey = "command_policy";
    private const string AllowedCommandsKey = "allowed_commands";
    private const string BindCredentialsKey = "bind_credentials_to_hosts";

    private readonly IModuleDatabase _database = database;

    /// <summary>Raised after settings are saved so caches (e.g. the activity log level) refresh.</summary>
    public event EventHandler? SettingsChanged;

    // ── Settings ────────────────────────────────────────────────────────────

    /// <summary>Reads just the MCP log level key (L1: avoids loading the whole settings table).</summary>
    public SshMcpLogLevel LoadLogLevel()
    {
        IReadOnlyList<string> rows = _database.Query(
            "SELECT value FROM mcp_ssh_settings WHERE key = $key LIMIT 1;",
            reader => reader.GetString(0),
            command => AddParameter(command, "$key", McpLogLevelKey));

        return rows.Count > 0 && Enum.TryParse(rows[0], ignoreCase: true, out SshMcpLogLevel level)
            ? level
            : SshMcpLogLevel.Connectivity;
    }

    public SshSettings LoadSettings()
    {
        Dictionary<string, string> values = LoadKeyValueTable("mcp_ssh_settings");

        return new SshSettings
        {
            ConnectToolEnabled = ReadBool(values, ConnectEnabledKey, true),
            ExecToolEnabled = ReadBool(values, ExecEnabledKey, true),
            DisconnectToolEnabled = ReadBool(values, DisconnectEnabledKey, true),
            ListToolEnabled = ReadBool(values, ListEnabledKey, true),
            DefaultIdleTimeoutSeconds = Math.Clamp(ReadInt(values, DefaultIdleTimeoutKey, 600), 0, 86_400),
            CommandTimeoutSeconds = Math.Clamp(ReadInt(values, CommandTimeoutKey, 60), 5, 3_600),
            MaxOutputChars = Math.Clamp(ReadInt(values, MaxOutputCharsKey, 20_000), 1_000, 200_000),
            McpLogLevel = ReadLogLevel(values, McpLogLevelKey, SshMcpLogLevel.Connectivity),
            CommandPolicy = ReadEnum(values, CommandPolicyKey, SshCommandPolicy.Guarded),
            AllowedCommands = ReadString(values, AllowedCommandsKey, SshCommandGuard.DefaultAllowedCommands),
            BindCredentialsToStoredHosts = ReadBool(values, BindCredentialsKey, true),
        };
    }

    public void SaveSettings(SshSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        (string Key, string Value)[] values =
        [
            (ConnectEnabledKey, settings.ConnectToolEnabled ? "1" : "0"),
            (ExecEnabledKey, settings.ExecToolEnabled ? "1" : "0"),
            (DisconnectEnabledKey, settings.DisconnectToolEnabled ? "1" : "0"),
            (ListEnabledKey, settings.ListToolEnabled ? "1" : "0"),
            (DefaultIdleTimeoutKey, settings.DefaultIdleTimeoutSeconds.ToString()),
            (CommandTimeoutKey, settings.CommandTimeoutSeconds.ToString()),
            (MaxOutputCharsKey, settings.MaxOutputChars.ToString()),
            (McpLogLevelKey, settings.McpLogLevel.ToString()),
            (CommandPolicyKey, settings.CommandPolicy.ToString()),
            (AllowedCommandsKey, settings.AllowedCommands ?? SshCommandGuard.DefaultAllowedCommands),
            (BindCredentialsKey, settings.BindCredentialsToStoredHosts ? "1" : "0"),
        ];

        // M11: apply every key in one transaction so a failure or a concurrent writer cannot
        // leave a partially updated configuration (e.g. a new timeout with an old size cap).
        _database.ExecuteInTransaction((connection, transaction) =>
        {
            foreach ((string key, string value) in values)
            {
                using DbCommand command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    """
                    INSERT INTO mcp_ssh_settings (key, value) VALUES ($key, $value)
                    ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                    """;
                AddParameter(command, "$key", key);
                AddParameter(command, "$value", value);
                command.ExecuteNonQuery();
            }
        });

        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    // ── Stored connections ──────────────────────────────────────────────────

    public IReadOnlyList<SshStoredConnection> LoadConnections() =>
        _database.Query(
            """
            SELECT id, name, host, port, username, credential_name, idle_timeout_seconds
            FROM mcp_ssh_connections
            ORDER BY name;
            """,
            reader => new SshStoredConnection
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                Host = reader.GetString(2),
                Port = reader.GetInt32(3),
                Username = reader.GetString(4),
                CredentialName = reader.IsDBNull(5) ? null : reader.GetString(5),
                IdleTimeoutSeconds = reader.GetInt32(6),
            });

    /// <summary>Looks up a stored connection by its unique name (case-insensitive).</summary>
    public SshStoredConnection? FindConnectionByName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        IReadOnlyList<SshStoredConnection> matches = _database.Query(
            """
            SELECT id, name, host, port, username, credential_name, idle_timeout_seconds
            FROM mcp_ssh_connections
            WHERE name = $name COLLATE NOCASE
            LIMIT 1;
            """,
            reader => new SshStoredConnection
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                Host = reader.GetString(2),
                Port = reader.GetInt32(3),
                Username = reader.GetString(4),
                CredentialName = reader.IsDBNull(5) ? null : reader.GetString(5),
                IdleTimeoutSeconds = reader.GetInt32(6),
            },
            command => AddParameter(command, "$name", name.Trim()));

        return matches.Count > 0 ? matches[0] : null;
    }

    /// <summary>Inserts a new stored connection and returns its database identity.</summary>
    public int InsertConnection(SshStoredConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        object? id = _database.ExecuteScalar(
            """
            INSERT INTO mcp_ssh_connections (name, host, port, username, credential_name, idle_timeout_seconds)
            VALUES ($name, $host, $port, $username, $credentialName, $idleTimeout);
            SELECT last_insert_rowid();
            """,
            command => ConfigureConnectionParameters(command, connection));

        return Convert.ToInt32(id);
    }

    /// <summary>Updates an existing stored connection identified by <see cref="SshStoredConnection.Id"/>.</summary>
    public void UpdateConnection(SshStoredConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        _database.Execute(
            """
            UPDATE mcp_ssh_connections
            SET name = $name, host = $host, port = $port, username = $username,
                credential_name = $credentialName, idle_timeout_seconds = $idleTimeout
            WHERE id = $id;
            """,
            command =>
            {
                ConfigureConnectionParameters(command, connection);
                AddParameter(command, "$id", connection.Id);
            });
    }

    public void DeleteConnection(int id) =>
        _database.Execute(
            "DELETE FROM mcp_ssh_connections WHERE id = $id;",
            command => AddParameter(command, "$id", id));

    /// <summary>
    /// Brings the stored connections in line with a whole list, matched by name. Applied as a diff
    /// rather than delete-then-insert so an interrupted save cannot leave the operator with no
    /// connections at all.
    /// </summary>
    public void ReplaceConnections(IEnumerable<SshStoredConnection> connections)
    {
        List<SshStoredConnection> desired = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SshStoredConnection c in connections)
        {
            string name = (c.Name ?? string.Empty).Trim();
            if (name.Length == 0 || !seen.Add(name)) continue;
            c.Name = name;
            desired.Add(c);
        }

        IReadOnlyList<SshStoredConnection> current = LoadConnections();
        var byName = new Dictionary<string, SshStoredConnection>(StringComparer.OrdinalIgnoreCase);
        foreach (SshStoredConnection c in current)
            byName[c.Name] = c;

        foreach (SshStoredConnection stale in current.Where(r => !seen.Contains(r.Name)))
            DeleteConnection(stale.Id);

        foreach (SshStoredConnection want in desired)
        {
            if (byName.TryGetValue(want.Name, out SshStoredConnection? existing))
            {
                want.Id = existing.Id;
                UpdateConnection(want);
            }
            else
            {
                want.Id = 0;
                InsertConnection(want);
            }
        }
    }

    // ── Trust-on-first-use host keys ────────────────────────────────────────

    /// <summary>Returns the stored host-key fingerprint for a host:port, or null if unseen.</summary>
    public string? GetHostKeyFingerprint(string hostId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostId);

        IReadOnlyList<string> matches = _database.Query(
            "SELECT fingerprint FROM mcp_ssh_host_keys WHERE host_id = $id LIMIT 1;",
            reader => reader.GetString(0),
            command => AddParameter(command, "$id", hostId));

        return matches.Count > 0 ? matches[0] : null;
    }

    /// <summary>
    /// Records the first host key seen for a host:port. INSERT OR IGNORE ensures an existing
    /// fingerprint is never silently overwritten — a changed key must be rejected, not replaced.
    /// </summary>
    public void SaveHostKeyFingerprint(string hostId, string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);

        _database.Execute(
            """
            INSERT OR IGNORE INTO mcp_ssh_host_keys (host_id, fingerprint, first_seen_utc)
            VALUES ($id, $fp, $ts);
            """,
            command =>
            {
                AddParameter(command, "$id", hostId);
                AddParameter(command, "$fp", fingerprint);
                AddParameter(command, "$ts", DateTime.UtcNow.ToString("o"));
            });
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static void ConfigureConnectionParameters(DbCommand command, SshStoredConnection connection)
    {
        AddParameter(command, "$name", connection.Name.Trim());
        AddParameter(command, "$host", connection.Host.Trim());
        AddParameter(command, "$port", connection.Port);
        AddParameter(command, "$username", connection.Username.Trim());
        AddParameter(command, "$credentialName", connection.CredentialName);
        AddParameter(command, "$idleTimeout", Math.Max(connection.IdleTimeoutSeconds, 0));
    }

    private Dictionary<string, string> LoadKeyValueTable(string table)
    {
        // Only allow known safe table names to prevent SQL injection if
        // callers are changed in the future to accept external input.
        if (table is not ("mcp_ssh_settings" or "mcp_ssh_connections"))
            throw new ArgumentException($"Unknown table name: {table}", nameof(table));

        IReadOnlyList<KeyValuePair<string, string>> rows = _database.Query(
            $"SELECT key, value FROM {table};",
            reader => new KeyValuePair<string, string>(reader.GetString(0), reader.GetString(1)));

        return new Dictionary<string, string>(rows, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Creates and adds a parameter in a provider-agnostic way.</summary>
    private static void AddParameter(DbCommand command, string name, object? value)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private static bool ReadBool(Dictionary<string, string> values, string key, bool fallback) =>
        values.TryGetValue(key, out string? raw) ? raw is "1" or "true" : fallback;

    private static int ReadInt(Dictionary<string, string> values, string key, int fallback) =>
        values.TryGetValue(key, out string? raw) && int.TryParse(raw, out int parsed) ? parsed : fallback;

    private static SshMcpLogLevel ReadLogLevel(Dictionary<string, string> values, string key, SshMcpLogLevel fallback) =>
        values.TryGetValue(key, out string? raw) && Enum.TryParse(raw, ignoreCase: true, out SshMcpLogLevel level)
            ? level
            : fallback;

    private static string ReadString(Dictionary<string, string> values, string key, string fallback) =>
        values.TryGetValue(key, out string? raw) && !string.IsNullOrWhiteSpace(raw) ? raw : fallback;

    private static TEnum ReadEnum<TEnum>(Dictionary<string, string> values, string key, TEnum fallback)
        where TEnum : struct, Enum =>
        values.TryGetValue(key, out string? raw) && Enum.TryParse(raw, ignoreCase: true, out TEnum parsed)
            ? parsed
            : fallback;
}
