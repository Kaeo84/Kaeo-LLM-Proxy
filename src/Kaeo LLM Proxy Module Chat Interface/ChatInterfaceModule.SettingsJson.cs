using System.Text.Json;
using System.Text.Json.Nodes;
using Kaeo.LlmProxy.Core.Modules;

namespace Kaeo.LlmProxy.Module.ChatInterface;

/// <summary>
/// JSON settings surface for the web dashboard, over the same persisted settings the WinForms config
/// page edits: the <c>mcp_chat_settings</c> toggles and limits plus the channels in
/// <c>mcp_chat_channels</c>.
/// </summary>
/// <remarks>
/// Two things are deliberately not round-tripped verbatim. The webhook URL embeds a secret token, so
/// it is never sent to the browser — only a <c>hasWebhookUrl</c> marker is, and an omitted URL on
/// save leaves the stored one alone. And <c>config_json</c> is unpacked into the individual settings
/// each provider actually needs, so the dashboard can offer a labelled box per value instead of a
/// JSON blob; unknown keys already in that document are preserved.
/// </remarks>
public sealed partial class ChatInterfaceModule : IModuleSettingsJson
{
    internal const string ChannelsProperty = "channels";

    private static readonly string[] KnownProviders = ["discord", "teams", "slack", "googlechat", "zoom"];

    /// <summary>Discord's send transport when the channel has not chosen one: webhook, else bot API.</summary>
    internal const string DefaultSendMode = "auto";

    private static readonly string[] KnownSendModes = ["auto", "webhook", "bot"];

    string IModuleSettingsJson.GetSettingsJson()
    {
        JsonObject doc = ModuleSettingsJson.SerializeObject(Repository.LoadSettings());

        doc[ChannelsProperty] = new JsonArray(Repository.LoadChannels()
            .Select(c =>
            {
                JsonObject channel = new()
                {
                    ["name"] = c.Name,
                    ["providerType"] = c.ProviderType,
                    ["target"] = c.Target,
                    ["credentialName"] = c.CredentialName,
                    ["enabled"] = c.Enabled,
                    ["pollIntervalSeconds"] = c.PollIntervalSeconds,
                    ["allowedRepliers"] = c.AllowedRepliers,
                    ["hasWebhookUrl"] = !string.IsNullOrWhiteSpace(c.WebhookUrl),
                };
                foreach ((string key, string jsonKey) in ConfigKeys)
                    channel[key] = ChatProviderSupport.GetConfigValue(c, jsonKey);
                // Unset means "whatever the provider has always done", which for Discord is to prefer
                // a webhook and fall back to the bot API. Materialise that so the dropdown shows the
                // mode in force rather than a blank that hides the fields the mode depends on.
                channel["sendMode"] = ChatProviderSupport.GetConfigValue(c, "sendMode") ?? DefaultSendMode;
                return (JsonNode)channel;
            })
            .ToArray());

        return ModuleSettingsJson.ToJson(doc);
    }

    /// <summary>Unpacked config_json values: (property in the settings document, key inside config_json).</summary>
    private static readonly (string Property, string ConfigKey)[] ConfigKeys =
    [
        ("tenantId", "tenantId"),
        ("clientId", "clientId"),
        ("chatId", "chatId"),
        ("accountId", "accountId"),
    ];

    void IModuleSettingsJson.ApplySettingsJson(string json)
    {
        ChatSettings settings = ModuleSettingsJson.Deserialize<ChatSettings>(json);

        ModuleSettingsJson.RequireRange(settings.DefaultAskTimeoutSeconds, 10, 3_600, nameof(settings.DefaultAskTimeoutSeconds));
        ModuleSettingsJson.RequireRange(settings.MaxMessageChars, 500, 50_000, nameof(settings.MaxMessageChars));
        ModuleSettingsJson.RequireRange(settings.DefaultPollIntervalSeconds, 5, 300, nameof(settings.DefaultPollIntervalSeconds));
        ModuleSettingsJson.RequireDefinedEnum(settings.McpLogLevel, nameof(settings.McpLogLevel));

        Repository.SaveSettings(settings);

        List<ChannelDto>? stored = ModuleSettingsJson.ReadCollection<ChannelDto>(json, ChannelsProperty);
        if (stored is null) return;

        var existing = new Dictionary<string, ChatChannelConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (ChatChannelConfig c in Repository.LoadChannels())
            existing[c.Name] = c;

        List<ChatChannelConfig> parsed = [];
        foreach (ChannelDto c in stored)
        {
            string name = (c.Name ?? string.Empty).Trim();
            if (name.Length == 0) continue;

            string provider = (c.ProviderType ?? string.Empty).Trim().ToLowerInvariant();
            if (Array.IndexOf(KnownProviders, provider) < 0)
                throw new ArgumentException($"Channel '{name}' has an unknown provider '{provider}'.");

            string target = (c.Target ?? string.Empty).Trim();
            string sendMode = ResolveSendMode(provider, c.SendMode);
            bool webhookProvider = provider is "teams" or "googlechat";
            bool hasStoredWebhook = existing.TryGetValue(name, out ChatChannelConfig? prior)
                && !string.IsNullOrWhiteSpace(prior.WebhookUrl);
            bool discordWebhook = provider == "discord" && sendMode is "webhook" or "auto";
            if (!webhookProvider && !discordWebhook && target.Length == 0)
                throw new ArgumentException($"Channel '{name}' needs a target channel id for this provider.");
            if (webhookProvider && string.IsNullOrWhiteSpace(c.WebhookUrl) && !hasStoredWebhook)
                throw new ArgumentException($"Channel '{name}' needs a webhook URL to send on this provider.");
            if (provider == "discord" && sendMode == "webhook"
                && string.IsNullOrWhiteSpace(c.WebhookUrl) && !hasStoredWebhook)
            {
                throw new ArgumentException($"Channel '{name}' is set to send through a webhook but has no webhook URL.");
            }
            if (provider == "discord" && sendMode == "bot")
            {
                if (target.Length == 0)
                    throw new ArgumentException($"Channel '{name}' sends through the bot API, so it needs a channel id.");
                bool hasCredential = !string.IsNullOrWhiteSpace(c.CredentialName)
                    || (existing.TryGetValue(name, out ChatChannelConfig? priorBot) && !string.IsNullOrWhiteSpace(priorBot.CredentialName));
                if (!hasCredential)
                    throw new ArgumentException($"Channel '{name}' sends through the bot API, so it needs a credential holding the bot token.");
            }
            if (provider == "googlechat" && target.Length > 0
                && !target.StartsWith("spaces/", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Channel '{name}': the Google Chat target must look like 'spaces/AAAA'.");
            }
            if (!string.IsNullOrWhiteSpace(c.WebhookUrl)
                && (!Uri.TryCreate(c.WebhookUrl, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new ArgumentException($"Channel '{name}': the webhook URL must be an absolute https URL.");
            }

            existing.TryGetValue(name, out ChatChannelConfig? previous);
            string? configJson = BuildConfigJson(previous?.ConfigJson, c);
            if (provider == "zoom" && ReadConfigValue(configJson, "accountId") is null)
                throw new ArgumentException($"Channel '{name}' needs an account id for Zoom (Server-to-Server OAuth app).");

            // The webhook URL is never sent to the browser, so a blank on save means "unchanged" —
            // the same rule every other secret on this page follows.
            string? webhookUrl = string.IsNullOrWhiteSpace(c.WebhookUrl)
                ? previous?.WebhookUrl
                : c.WebhookUrl.Trim();

            parsed.Add(new ChatChannelConfig
            {
                Name = name,
                ProviderType = provider,
                Target = target,
                CredentialName = string.IsNullOrWhiteSpace(c.CredentialName) ? null : c.CredentialName.Trim(),
                WebhookUrl = webhookUrl,
                ConfigJson = configJson,
                Enabled = c.Enabled,
                PollIntervalSeconds = Math.Clamp(c.PollIntervalSeconds == 0 ? 15 : c.PollIntervalSeconds, 5, 300),
                AllowedRepliers = c.AllowedRepliers?.Trim() ?? string.Empty,
            });
        }

        Repository.ReplaceChannels(parsed);
    }

    /// <summary>
    /// Rebuilds config_json from the unpacked values while keeping any keys this module does not
    /// know about, so a provider added later does not lose its configuration through this page.
    /// </summary>
    private static string? BuildConfigJson(string? existingJson, ChannelDto channel)
    {
        JsonObject config;
        try
        {
            config = string.IsNullOrWhiteSpace(existingJson)
                ? []
                : JsonNode.Parse(existingJson)?.AsObject() ?? [];
        }
        catch (JsonException)
        {
            config = [];
        }

        foreach ((string property, string configKey) in ConfigKeys)
        {
            string? value = property switch
            {
                "tenantId" => channel.TenantId,
                "clientId" => channel.ClientId,
                "chatId" => channel.ChatId,
                "accountId" => channel.AccountId,
                _ => null,
            };
            value = (value ?? string.Empty).Trim();
            if (value.Length > 0) config[configKey] = value;
            else config.Remove(configKey);
        }

        // The transport is a Discord notion; storing it against another provider would leave a key
        // nothing reads behind after the channel is switched over.
        string sendMode = ResolveSendMode((channel.ProviderType ?? string.Empty).Trim(), channel.SendMode);
        if (string.Equals((channel.ProviderType ?? string.Empty).Trim(), "discord", StringComparison.OrdinalIgnoreCase)
            && sendMode != DefaultSendMode)
        {
            config["sendMode"] = sendMode;
        }
        else
        {
            config.Remove("sendMode");
        }

        return config.Count == 0 ? null : config.ToJsonString();
    }

    /// <summary>Normalises the requested transport; blank means the provider's default.</summary>
    private static string ResolveSendMode(string provider, string? requested)
    {
        string mode = (requested ?? string.Empty).Trim().ToLowerInvariant();
        if (mode.Length == 0) return DefaultSendMode;
        if (Array.IndexOf(KnownSendModes, mode) < 0)
            throw new ArgumentException($"'{mode}' is not a send mode. Expected one of: {string.Join(", ", KnownSendModes)}.");
        // Only Discord has more than one transport; every other provider reports the default so the
        // value the dashboard round-trips stays honest about what will actually happen.
        return provider == "discord" ? mode : DefaultSendMode;
    }

    private static string? ReadConfigValue(string? configJson, string key)
    {
        if (string.IsNullOrWhiteSpace(configJson)) return null;
        try
        {
            JsonNode? node = JsonNode.Parse(configJson);
            string? value = node?[key]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class ChannelDto
    {
        public string? Name { get; set; }
        public string? ProviderType { get; set; }
        public string? Target { get; set; }
        public string? CredentialName { get; set; }
        public string? WebhookUrl { get; set; }
        public bool Enabled { get; set; } = true;
        public int PollIntervalSeconds { get; set; }
        public string? AllowedRepliers { get; set; }
        public string? TenantId { get; set; }
        public string? ClientId { get; set; }
        public string? ChatId { get; set; }
        public string? AccountId { get; set; }
        public string? SendMode { get; set; }
    }
}