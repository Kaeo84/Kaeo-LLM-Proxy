using System.Data.Common;
using System.Text.Json;
using Kaeo.LlmProxy.Core.Modules;

namespace Kaeo.LlmProxy.Module.WebBrowsing.Core;

/// <summary>
/// Reads and writes the module's configuration in <c>mcp_web_browsing_settings</c>, a key/value
/// table in the shared application database. Every limit is clamped on the way out so a row edited
/// by hand — or left over from an older build — cannot put an absurd value in front of the browser.
/// </summary>
public sealed class WebBrowsingRepository
{
    private const string SettingsTable = "mcp_web_browsing_settings";

    private const string BrowserKey = "browser";
    private const string HeadlessKey = "headless";
    private const string IdleTimeoutKey = "idleTimeoutMinutes";
    private const string NavigationTimeoutKey = "navigationTimeoutSeconds";
    private const string MaxTextCharsKey = "maxTextChars";
    private const string MaxScreenshotKey = "maxScreenshotBytes";
    private const string AllowLocalKey = "allowLocalNetworks";
    private const string InteractionKey = "interactionToolsEnabled";
    private const string ScreenshotKey = "screenshotToolEnabled";
    private const string BlockMediaKey = "blockImagesAndMedia";
    private const string UserAgentKey = "userAgent";
    private const string AllowedDomainsKey = "allowedDomains";
    private const string DeniedDomainsKey = "deniedDomains";
    private const string ExecutablePathKey = "browserExecutablePath";

    private static readonly JsonSerializerOptions ListJsonOptions = new()
    {
        WriteIndented = false,
    };

    private readonly IModuleDatabase _database;

    public WebBrowsingRepository(IModuleDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public WebBrowsingSettings LoadSettings()
    {
        Dictionary<string, string> values = LoadKeyValueTable();

        return new WebBrowsingSettings
        {
            Browser = BrowserKinds.Normalize(ReadString(values, BrowserKey, BrowserKinds.Chromium)) ?? BrowserKinds.Chromium,
            Headless = ReadBool(values, HeadlessKey, true),
            IdleTimeoutMinutes = Math.Clamp(ReadInt(values, IdleTimeoutKey, 10), 1, 240),
            NavigationTimeoutSeconds = Math.Clamp(ReadInt(values, NavigationTimeoutKey, 30), 5, 300),
            MaxTextChars = Math.Clamp(ReadInt(values, MaxTextCharsKey, 20_000), 500, 500_000),
            MaxScreenshotBytes = Math.Clamp(ReadInt(values, MaxScreenshotKey, 2_000_000), 50_000, 20_000_000),
            AllowLocalNetworks = ReadBool(values, AllowLocalKey, false),
            InteractionToolsEnabled = ReadBool(values, InteractionKey, false),
            ScreenshotToolEnabled = ReadBool(values, ScreenshotKey, true),
            BlockImagesAndMedia = ReadBool(values, BlockMediaKey, true),
            UserAgent = ReadString(values, UserAgentKey, string.Empty),
            AllowedDomains = [.. ReadRules(values, AllowedDomainsKey)],
            DeniedDomains = [.. ReadRules(values, DeniedDomainsKey)],
            BrowserExecutablePath = ReadString(values, ExecutablePathKey, string.Empty),
        };
    }

    public void SaveSettings(WebBrowsingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        (string Key, string Value)[] values =
        [
            (BrowserKey, BrowserKinds.Normalize(settings.Browser) ?? BrowserKinds.Chromium),
            (HeadlessKey, settings.Headless ? "1" : "0"),
            (IdleTimeoutKey, settings.IdleTimeoutMinutes.ToString()),
            (NavigationTimeoutKey, settings.NavigationTimeoutSeconds.ToString()),
            (MaxTextCharsKey, settings.MaxTextChars.ToString()),
            (MaxScreenshotKey, settings.MaxScreenshotBytes.ToString()),
            (AllowLocalKey, settings.AllowLocalNetworks ? "1" : "0"),
            (InteractionKey, settings.InteractionToolsEnabled ? "1" : "0"),
            (ScreenshotKey, settings.ScreenshotToolEnabled ? "1" : "0"),
            (BlockMediaKey, settings.BlockImagesAndMedia ? "1" : "0"),
            (UserAgentKey, settings.UserAgent.Trim()),
            (ExecutablePathKey, settings.BrowserExecutablePath.Trim()),
        ];

        // One transaction so a failure cannot leave half a configuration. The domain lists and the
        // user agent are written explicitly, including as empty values, so clearing them clears them
        // rather than silently restoring the previous contents.
        _database.ExecuteInTransaction((connection, transaction) =>
        {
            foreach ((string key, string value) in values)
                UpsertKeyValue(connection, transaction, key, value);

            UpsertKeyValue(connection, transaction, AllowedDomainsKey, WriteRules(settings.AllowedDomains));
            UpsertKeyValue(connection, transaction, DeniedDomainsKey, WriteRules(settings.DeniedDomains));
        });
    }

    // ── Key/value plumbing ───────────────────────────────────────────────────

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
            INSERT INTO mcp_web_browsing_settings (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        AddParameter(command, "$key", key);
        AddParameter(command, "$value", value);
        command.ExecuteNonQuery();
    }

    private static string ReadString(Dictionary<string, string> values, string key, string fallback) =>
        values.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;

    private static bool ReadBool(Dictionary<string, string> values, string key, bool fallback)
    {
        if (!values.TryGetValue(key, out string? value)) return fallback;
        if (value == "1") return true;
        if (value == "0") return false;
        return bool.TryParse(value, out bool parsed) ? parsed : fallback;
    }

    private static int ReadInt(Dictionary<string, string> values, string key, int fallback) =>
        values.TryGetValue(key, out string? value) && int.TryParse(value, out int parsed) ? parsed : fallback;

    /// <summary>
    /// Reads a domain list. Stored as a JSON array of rules — each a <c>{pattern, isEnabled}</c>
    /// object, or a bare string left by an older build or a hand edit, which reads as an enabled
    /// rule. A hand-edited row of newline- or comma-separated hosts is also accepted, because that
    /// is what an operator reaches for before they read the code. Entries are trimmed, lower-cased
    /// and de-duplicated, and blanks are dropped.
    /// </summary>
    private static IReadOnlyList<DomainRule> ReadRules(Dictionary<string, string> values, string key)
    {
        if (!values.TryGetValue(key, out string? raw) || string.IsNullOrWhiteSpace(raw))
            return [];

        List<DomainRule> entries = [];

        string text = raw.Trim();
        if (text.StartsWith('['))
        {
            try
            {
                List<DomainRule>? parsed = JsonSerializer.Deserialize<List<DomainRule>>(text, ListJsonOptions);
                if (parsed is not null)
                {
                    entries.AddRange(parsed);
                    return CleanRules(entries);
                }
            }
            catch (JsonException)
            {
                // Fall through to the plain-text reading below.
            }
        }

        entries.AddRange(text.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => (DomainRule)entry));

        return CleanRules(entries);
    }

    /// <summary>
    /// Trims, lower-cases and de-duplicates raw rules, dropping blanks. An empty result is a
    /// genuinely empty list — it must never be re-read as text, or a stored <c>[]</c> would come
    /// back as a domain named <c>[]</c>. Brackets and quotes are also shed so a hand-edited
    /// <c>[example.com, other.test]</c>, which is not valid JSON, still reads as two hosts. The
    /// first occurrence of a pattern wins, including whether it is enabled.
    /// </summary>
    private static List<DomainRule> CleanRules(IEnumerable<DomainRule?> entries)
    {
        List<DomainRule> cleaned = [];
        foreach (DomainRule? rule in entries)
        {
            if (rule is null) continue;
            string host = rule.Pattern
                .Trim()
                .Trim('[', ']', '"', '\'')
                .Trim()
                .ToLowerInvariant()
                .TrimEnd('.');
            if (host.Length == 0) continue;
            if (cleaned.Any(existing => existing.Pattern.Equals(host, StringComparison.OrdinalIgnoreCase))) continue;
            cleaned.Add(rule with { Pattern = host });
        }

        return cleaned;
    }

    private static string WriteRules(IReadOnlyList<DomainRule>? entries)
    {
        return JsonSerializer.Serialize(CleanRules(entries ?? []), ListJsonOptions);
    }

    /// <summary>Creates and adds a parameter in a provider-agnostic way.</summary>
    private static void AddParameter(DbCommand command, string name, object? value)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}
