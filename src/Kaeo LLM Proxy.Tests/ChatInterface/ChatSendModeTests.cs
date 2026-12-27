using System.Text.Json;
using System.Text.Json.Nodes;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Module.ChatInterface;
using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// Discord can deliver through an incoming webhook or through the bot API, and a channel now says
/// which. These cover the three places that have to agree on the choice: the provider that sends,
/// the JSON surface the dashboard saves, and the visibility rules that decide which boxes the page
/// shows for the mode in force.
/// </summary>
public class ChatSendModeTests
{
    private const string WebhookUrl = "https://discord.com/api/webhooks/1234567890/secret-token";

    // ------------------------------------------------------------------ provider

    private sealed class FakeSecrets : ISecretProvider
    {
        public IReadOnlyList<string> ListCredentialNames() => [];
        public string? ResolveSecret(string credentialName) => null;
        public CredentialMaterial? ResolveCredential(string credentialName) => null;
    }

    private static DiscordChatProvider Provider() => new(new FakeSecrets());

    private static ChatChannelConfig Channel(string? sendMode, string? webhookUrl = null,
        string target = "", string? credentialName = null) => new()
    {
        Id = 1,
        Name = "Test Channel",
        ProviderType = "discord",
        Target = target,
        WebhookUrl = webhookUrl,
        CredentialName = credentialName,
        ConfigJson = sendMode is null ? null : new JsonObject { ["sendMode"] = sendMode }.ToJsonString(),
    };

    [Fact]
    public async Task SendAsync_WebhookModeWithoutWebhookUrl_ThrowsInsteadOfFallingBackToTheBot()
    {
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Provider().SendAsync(Channel("webhook", target: "999", credentialName: "bot"), "hi", CancellationToken.None));
        Assert.Contains("no webhook URL", error.Message);
    }

    [Fact]
    public async Task SendAsync_BotModeWithWebhookConfigured_IgnoresTheWebhook()
    {
        // The credential resolves to nothing, so reaching the credential guard proves the webhook
        // was skipped — a webhook send would have gone straight to the network instead.
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Provider().SendAsync(
                Channel("bot", WebhookUrl, "999", "bot"), "hi", CancellationToken.None));
        Assert.Contains("credential", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SendAsync_BotModeWithoutTarget_ExplainsTheBotRequirement()
    {
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Provider().SendAsync(Channel("bot", WebhookUrl, credentialName: "bot"), "hi", CancellationToken.None));
        Assert.Contains("bot API", error.Message);
    }

    [Fact]
    public async Task SendAsync_NoSendMode_KeepsTheHistoricalWebhookPreference()
    {
        // Unset must behave exactly as it did before the choice existed: the webhook wins.
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Provider().SendAsync(Channel(null, "http://discord.com/api/webhooks/1/t"), "hi", CancellationToken.None));
        Assert.Contains("https", error.Message);
    }

    // ------------------------------------------------------------------ settings surface

    [Fact]
    public void GetSettingsJson_ChannelWithoutASendMode_ReportsAuto()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        Save(module, ChannelDoc("discord", target: "999", credentialName: null));

        Assert.Equal("auto", ReadChannel(module, "sendMode").GetString());
    }

    [Fact]
    public void ApplySettingsJson_BotSendMode_PersistsAndRoundTrips()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        Save(module, ChannelDoc("discord", target: "999", sendMode: "bot", credentialName: "bot"));

        Assert.Equal("bot", ReadChannel(module, "sendMode").GetString());

        ChatInterfaceModule reloaded = Load(fixture);
        Assert.Equal("bot", ReadChannel(reloaded, "sendMode").GetString());
    }

    [Fact]
    public void ApplySettingsJson_AutoSendMode_LeavesTheKeyOutOfStoredConfig()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        Save(module, ChannelDoc("discord", target: "999", sendMode: "bot", credentialName: "bot"));
        Save(module, ChannelDoc("discord", target: "999", sendMode: "auto", credentialName: "bot"));

        // "auto" is what an unset channel means, so writing it down would only add a key that
        // nothing needs and that a later default change would contradict.
        Assert.Equal("auto", ReadChannel(module, "sendMode").GetString());
        Assert.Null(ConfigValue(module, "sendMode"));
    }

    [Fact]
    public void ApplySettingsJson_NonDiscordProvider_NeverStoresASendMode()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        Save(module, ChannelDoc("slack", target: "C123", sendMode: "bot", credentialName: "bot"));

        Assert.Equal("auto", ReadChannel(module, "sendMode").GetString());
        Assert.Null(ConfigValue(module, "sendMode"));
    }

    [Fact]
    public void ApplySettingsJson_UnknownSendMode_IsRejected()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        ArgumentException error = Assert.Throws<ArgumentException>(
            () => Save(module, ChannelDoc("discord", target: "999", sendMode: "carrier-pigeon", credentialName: "bot")));
        Assert.Contains("carrier-pigeon", error.Message);
    }

    [Fact]
    public void ApplySettingsJson_WebhookModeWithoutAWebhook_IsRejected()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        ArgumentException error = Assert.Throws<ArgumentException>(
            () => Save(module, ChannelDoc("discord", target: "999", sendMode: "webhook", credentialName: "bot")));
        Assert.Contains("webhook", error.Message);
    }

    [Fact]
    public void ApplySettingsJson_BotModeWithoutACredential_IsRejected()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        ArgumentException error = Assert.Throws<ArgumentException>(
            () => Save(module, ChannelDoc("discord", target: "999", sendMode: "bot")));
        Assert.Contains("bot API", error.Message);
    }

    [Fact]
    public void ApplySettingsJson_BlankWebhookUrl_KeepsTheStoredOne()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        Save(module, ChannelDoc("discord", sendMode: "webhook", webhookUrl: WebhookUrl));
        Assert.True(ReadChannel(module, "hasWebhookUrl").GetBoolean());

        // The URL is never sent to the browser, so a save that omits it means "unchanged".
        Save(module, ChannelDoc("discord", sendMode: "webhook"));
        Assert.True(ReadChannel(module, "hasWebhookUrl").GetBoolean());
    }

    // ------------------------------------------------------------------ visibility rules

    [Fact]
    public void ChannelRowRules_OnlyExposeTheFieldsTheChosenModeUses()
    {
        ChatInterfaceModule module = new();
        ModuleSettingsField channels = ((IModuleSettingsSchema)module).GetSettingsSchema().Groups
            .SelectMany(g => g.Fields)
            .Single(f => f.Path == "channels");

        JsonNode Row(string provider, string mode) => new JsonObject
        {
            ["providerType"] = provider,
            ["sendMode"] = mode,
            ["name"] = "x",
            ["target"] = "999",
            ["credentialName"] = "bot",
            ["webhookUrl"] = WebhookUrl,
        };

        Assert.True(Shows(channels, Row("discord", "bot"), "target"));
        Assert.False(Shows(channels, Row("discord", "webhook"), "target"));
        Assert.True(Shows(channels, Row("discord", "auto"), "target"));
        Assert.True(Shows(channels, Row("slack", "auto"), "target"));

        Assert.False(Shows(channels, Row("discord", "bot"), "webhookUrl"));
        Assert.True(Shows(channels, Row("discord", "auto"), "webhookUrl"));
        Assert.True(Shows(channels, Row("discord", "webhook"), "webhookUrl"));
        Assert.True(Shows(channels, Row("teams", "auto"), "webhookUrl"));

        // The bot token is meaningless in webhook mode, and the generic credential box is Discord's
        // only under the bot API.
        Assert.False(Shows(channels, Row("discord", "webhook"), "credentialName"));
        Assert.True(Shows(channels, Row("teams", "auto"), "credentialName"));

        // The mode selector itself belongs to Discord alone.
        Assert.True(Shows(channels, Row("discord", "auto"), "sendMode"));
        Assert.False(Shows(channels, Row("zoom", "auto"), "sendMode"));
    }

    /// <summary>
    /// Whether the row would show an input for <paramref name="path"/>. Several item fields share a
    /// path — one per provider — and the renderer draws whichever of them the row's values satisfy.
    /// </summary>
    private static bool Shows(ModuleSettingsField records, JsonNode row, string path)
    {
        using JsonDocument parsed = JsonDocument.Parse(row.ToJsonString());
        JsonElement element = parsed.RootElement;
        object? Lookup(string p) => element.TryGetProperty(p, out JsonElement value)
            ? value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => value.GetString(),
                _ => value.ToString(),
            }
            : null;

        return records.ItemFields!
            .Where(f => f.Path == path)
            .Any(f => f.VisibleWhen is null || f.VisibleWhen.IsSatisfiedBy(Lookup));
    }

    // ------------------------------------------------------------------ helpers

    private static ChatInterfaceModule Load(Fixture fixture)
    {
        var module = new ChatInterfaceModule();
        module.Initialize(fixture.Context);
        return module;
    }

    private static void Save(ChatInterfaceModule module, JsonObject channel)
    {
        JsonObject doc = JsonNode.Parse(((IModuleSettingsJson)module).GetSettingsJson())!.AsObject();
        doc["channels"] = new JsonArray(channel);
        ((IModuleSettingsJson)module).ApplySettingsJson(doc.ToJsonString());
    }

    private static JsonObject ChannelDoc(string provider, string target = "", string? sendMode = null,
        string? credentialName = null, string? webhookUrl = null)
    {
        JsonObject channel = new()
        {
            ["name"] = "work",
            ["providerType"] = provider,
            ["target"] = target,
            ["enabled"] = true,
            ["pollIntervalSeconds"] = 15,
            ["allowedRepliers"] = string.Empty,
        };
        if (sendMode is not null) channel["sendMode"] = sendMode;
        if (credentialName is not null) channel["credentialName"] = credentialName;
        if (webhookUrl is not null) channel["webhookUrl"] = webhookUrl;
        return channel;
    }

    private static JsonElement ReadChannel(ChatInterfaceModule module, string property)
    {
        using JsonDocument doc = JsonDocument.Parse(((IModuleSettingsJson)module).GetSettingsJson());
        return doc.RootElement.GetProperty("channels")[0].GetProperty(property).Clone();
    }

    /// <summary>A key inside the stored channel's config_json, or null when it is absent.</summary>
    private static string? ConfigValue(ChatInterfaceModule module, string key) =>
        ChatProviderSupport.GetConfigValue(module.Repository.LoadChannels()[0], key);

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"kaeo-chatsendmode-{Guid.NewGuid():N}");

        public Fixture()
        {
            Directory.CreateDirectory(_directory);
            var logging = new LoggingSettings
            {
                ApplicationDatabasePath = Path.Combine(_directory, "app.db"),
            };
            Database = new AppDatabase(logging);
            Context = new ModuleContext(
                new ModuleDatabaseGateway(Database),
                new FakeSecrets(),
                new HostInfo("localhost", 11434, apiExplorerEnabled: false, openApiSpecUrl: null),
                new NoopActivityLog(),
                _directory);
        }

        public AppDatabase Database { get; }

        public ModuleContext Context { get; }

        public void Dispose()
        {
            Database.Dispose();
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of temp artifacts.
            }
        }
    }

    private sealed class NoopActivityLog : IMcpActivityLog
    {
        public void Write(McpActivityEntry entry)
        {
        }
    }
}
