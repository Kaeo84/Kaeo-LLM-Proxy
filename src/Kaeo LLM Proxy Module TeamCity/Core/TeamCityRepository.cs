using System.Data.Common;
using Kaeo.LlmProxy.Core.Modules;

namespace Kaeo.LlmProxy.Module.TeamCity.Core;

/// <summary>
/// Persistence for the TeamCity module: the key/value settings row set in
/// <c>mcp_teamcity_settings</c> and the known build types in <c>mcp_teamcity_build_types</c>.
/// </summary>
/// <remarks>
/// Talks only to <see cref="IModuleDatabase"/>'s ADO.NET surface so the module keeps no dependency
/// on the host's database implementation.
/// </remarks>
public sealed class TeamCityRepository
{
    private const string SettingsTable = "mcp_teamcity_settings";

    private const string ServerUrlKey = "serverUrl";
    private const string CredentialNameKey = "credentialName";
    private const string ProjectKey = "project";
    private const string StatusToolKey = "statusToolEnabled";
    private const string TriggerToolKey = "triggerToolEnabled";
    private const string ProvisioningToolKey = "provisioningToolEnabled";
    private const string TimeoutKey = "timeoutSeconds";
    private const string MaxWaitKey = "maxWaitSeconds";
    private const string MaxLogBytesKey = "maxLogBytes";
    private const string LogTailLinesKey = "logTailLines";
    private const string MaxArtifactBytesKey = "maxArtifactBytes";

    private readonly IModuleDatabase _database;

    public TeamCityRepository(IModuleDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    public TeamCitySettings LoadSettings()
    {
        Dictionary<string, string> values = LoadKeyValueTable();

        return new TeamCitySettings
        {
            ServerUrl = ReadString(values, ServerUrlKey, string.Empty),
            CredentialName = ReadOptionalString(values, CredentialNameKey),
            Project = ReadString(values, ProjectKey, string.Empty),
            StatusToolEnabled = ReadBool(values, StatusToolKey, true),
            TriggerToolEnabled = ReadBool(values, TriggerToolKey, false),
            ProvisioningToolEnabled = ReadBool(values, ProvisioningToolKey, false),
            TimeoutSeconds = Math.Clamp(ReadInt(values, TimeoutKey, 30), 5, 300),
            MaxWaitSeconds = Math.Clamp(ReadInt(values, MaxWaitKey, 900), 30, 3600),
            MaxLogBytes = Math.Clamp(ReadInt(values, MaxLogBytesKey, 200_000), 10_000, 2_000_000),
            LogTailLines = Math.Clamp(ReadInt(values, LogTailLinesKey, 500), 50, 5_000),
            MaxArtifactBytes = Math.Clamp(ReadInt(values, MaxArtifactBytesKey, 200_000), 1_000, 2_000_000),
            BuildTypes = [.. LoadBuildTypes()],
        };
    }

    public void SaveSettings(TeamCitySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        (string Key, string Value)[] values =
        [
            (ServerUrlKey, settings.ServerUrl.Trim()),
            (ProjectKey, settings.Project.Trim()),
            (StatusToolKey, settings.StatusToolEnabled ? "1" : "0"),
            (TriggerToolKey, settings.TriggerToolEnabled ? "1" : "0"),
            (ProvisioningToolKey, settings.ProvisioningToolEnabled ? "1" : "0"),
            (TimeoutKey, settings.TimeoutSeconds.ToString()),
            (MaxWaitKey, settings.MaxWaitSeconds.ToString()),
            (MaxLogBytesKey, settings.MaxLogBytes.ToString()),
            (LogTailLinesKey, settings.LogTailLines.ToString()),
            (MaxArtifactBytesKey, settings.MaxArtifactBytes.ToString()),
        ];

        // One transaction so a failure cannot leave half a configuration (e.g. a new server URL
        // paired with an old credential). credentialName is written explicitly, including as an
        // empty value, so clearing the credential actually clears it.
        _database.ExecuteInTransaction((connection, transaction) =>
        {
            foreach ((string key, string value) in values)
                UpsertKeyValue(connection, transaction, key, value);

            UpsertKeyValue(connection, transaction, CredentialNameKey,
                string.IsNullOrWhiteSpace(settings.CredentialName) ? string.Empty : settings.CredentialName.Trim());
        });
    }

    // ── Build types ──────────────────────────────────────────────────────────

    public IReadOnlyList<TeamCityBuildTypeConfig> LoadBuildTypes()
    {
        IReadOnlyList<TeamCityBuildTypeConfig> rows = _database.Query(
            """
            SELECT id, name, project FROM mcp_teamcity_build_types ORDER BY name;
            """,
            reader => new TeamCityBuildTypeConfig
            {
                Id = reader.GetString(0),
                Name = reader.IsDBNull(1) ? reader.GetString(0) : reader.GetString(1),
                Project = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
            });

        return rows;
    }

    /// <summary>
    /// Makes the stored build types match <paramref name="desired"/> exactly, keyed on the TeamCity
    /// build type id. An empty list clears the table, which returns the module to "every build in
    /// the configured project".
    /// </summary>
    public void ReplaceBuildTypes(IEnumerable<TeamCityBuildTypeConfig> desired)
    {
        ArgumentNullException.ThrowIfNull(desired);

        List<TeamCityBuildTypeConfig> wanted = desired
            .Select(d => new TeamCityBuildTypeConfig
            {
                Id = (d.Id ?? string.Empty).Trim(),
                Name = string.IsNullOrWhiteSpace(d.Name) ? (d.Id ?? string.Empty).Trim() : d.Name.Trim(),
                Project = (d.Project ?? string.Empty).Trim(),
            })
            .Where(d => d.Id.Length > 0)
            .GroupBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        Dictionary<string, TeamCityBuildTypeConfig> current = LoadBuildTypes()
            .ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);
        HashSet<string> wantedIds = wanted.Select(b => b.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        _database.ExecuteInTransaction((connection, transaction) =>
        {
            foreach (string stale in current.Keys.Where(id => !wantedIds.Contains(id)))
            {
                using DbCommand command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM mcp_teamcity_build_types WHERE id = $id;";
                AddParameter(command, "$id", stale);
                command.ExecuteNonQuery();
            }

            foreach (TeamCityBuildTypeConfig build in wanted)
            {
                using DbCommand command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    """
                    INSERT INTO mcp_teamcity_build_types (id, name, project) VALUES ($id, $name, $project)
                    ON CONFLICT(id) DO UPDATE SET name = excluded.name, project = excluded.project;
                    """;
                AddParameter(command, "$id", build.Id);
                AddParameter(command, "$name", build.Name);
                AddParameter(command, "$project", build.Project);
                command.ExecuteNonQuery();
            }
        });
    }

    /// <summary>
    /// Resolves a caller-supplied build name or id to a build type id. Matches the id first, then a
    /// stored display name. Returns null when the module has no matching entry, which stops a
    /// caller from reaching arbitrary build configurations outside the configured set.
    /// </summary>
    public string? ResolveBuildTypeId(string nameOrId)
    {
        string needle = (nameOrId ?? string.Empty).Trim();
        if (needle.Length == 0) return null;

        List<TeamCityBuildTypeConfig> known = [.. LoadBuildTypes()];

        TeamCityBuildTypeConfig? exact = known.FirstOrDefault(b => b.Id.Equals(needle, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact.Id;

        TeamCityBuildTypeConfig? byName = known.FirstOrDefault(b => b.Name.Equals(needle, StringComparison.OrdinalIgnoreCase));
        return byName?.Id;
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private Dictionary<string, string> LoadKeyValueTable()
    {
        IReadOnlyList<KeyValuePair<string, string>> rows = _database.Query(
            $"SELECT key, value FROM {SettingsTable};",
            reader => new KeyValuePair<string, string>(reader.GetString(0), reader.GetString(1)));

        return new Dictionary<string, string>(rows, StringComparer.OrdinalIgnoreCase);
    }

    private static void UpsertKeyValue(DbConnection connection, DbTransaction transaction, string key, string value)
    {
        using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO mcp_teamcity_settings (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        AddParameter(command, "$key", key);
        AddParameter(command, "$value", value);
        command.ExecuteNonQuery();
    }

    private static string ReadString(Dictionary<string, string> values, string key, string fallback) =>
        values.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;

    private static string? ReadOptionalString(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static bool ReadBool(Dictionary<string, string> values, string key, bool fallback)
    {
        if (!values.TryGetValue(key, out string? value)) return fallback;
        if (value == "1") return true;
        if (value == "0") return false;
        return bool.TryParse(value, out bool parsed) ? parsed : fallback;
    }

    private static int ReadInt(Dictionary<string, string> values, string key, int fallback) =>
        values.TryGetValue(key, out string? value) && int.TryParse(value, out int parsed) ? parsed : fallback;

    /// <summary>Creates and adds a parameter in a provider-agnostic way.</summary>
    private static void AddParameter(DbCommand command, string name, object? value)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}
