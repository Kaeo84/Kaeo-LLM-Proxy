using System.Text.Json.Nodes;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Module.ChatInterface;
using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// Two settings that decide who may steer a running task and where an unaddressed tool call goes.
/// Both are read on every chat call, so a value that fails to persist or that silently disappears
/// is a security decision made by accident rather than by the operator.
/// </summary>
public class ReplierAllowlistAndDefaultChannelTests
{
    // ── Who may answer a pending chat_ask ───────────────────────────────────

    [Theory]
    // An unset allowlist keeps the historical behaviour: anyone on the channel may answer.
    [InlineData("", "anyone", true)]
    [InlineData("   ", "anyone", true)]
    [InlineData(null, "anyone", true)]
    // A configured list admits exactly the people named, ignoring case and stray whitespace.
    [InlineData("Chad", "Chad", true)]
    [InlineData("Chad", "chad", true)]
    [InlineData("Chad, chad.doe", " chad.doe ", true)]
    [InlineData("Chad,,  chad.doe", "CHAD.DOE", true)]
    // Everyone else is refused, including people whose name merely contains a listed one.
    [InlineData("Chad", "Mallory", false)]
    [InlineData("Chad", "Chadwick", false)]
    [InlineData("Bob", "Bobby", false)]
    // "*" is the explicit "this channel is shared, admit anyone" escape hatch.
    [InlineData("*", "whoever", true)]
    [InlineData("Mallory, *", "whoever", true)]
    // With a list in force an unknown author is refused, and so is a message with no author at all.
    [InlineData("Chad", "", false)]
    [InlineData("Chad", null, false)]
    [InlineData("Chad", "   ", false)]
    public void IsAllowedReplier_OnlyAdmitsListedAuthors(string? allowlist, string? author, bool expected)
    {
        var channel = new ChatChannelConfig { Name = "oncall", AllowedRepliers = allowlist ?? string.Empty };

        Assert.Equal(expected, channel.IsAllowedReplier(author));
    }

    [Fact]
    public void IsAllowedReplier_AcceptsTheSameNameThePlatformReports()
    {
        // Display names differ in case between what the operator types and what the API returns.
        var channel = new ChatChannelConfig { AllowedRepliers = "chad.doe, Chad" };

        Assert.True(channel.IsAllowedReplier("CHAD.DOE"));
        Assert.True(channel.IsAllowedReplier("Chad"));
    }

    // ── Persistence ─────────────────────────────────────────────────────────

    [Fact]
    public void AllowedRepliers_SurvivesAnInsertAndUpdateRoundTrip()
    {
        using var fixture = new Fixture();
        ChatRepository repository = fixture.Module.Repository;

        repository.InsertChannel(NewChannel("oncall"));
        ChatChannelConfig inserted = repository.FindChannelByName("oncall")!;
        Assert.Equal("Chad, chad.doe", inserted.AllowedRepliers);

        inserted.AllowedRepliers = string.Empty;
        repository.UpdateChannel(inserted);
        Assert.Equal(string.Empty, repository.FindChannelByName("oncall")!.AllowedRepliers);
    }

    [Fact]
    public void AllowedRepliers_DefaultsToEmptyForChannelsSavedWithoutIt()
    {
        using var fixture = new Fixture();
        ChatRepository repository = fixture.Module.Repository;

        repository.InsertChannel(new ChatChannelConfig { Name = "notify", ProviderType = "slack", Target = "C1" });

        Assert.Equal(string.Empty, repository.LoadChannels().Single().AllowedRepliers);
    }

    [Fact]
    public void DefaultChannelName_SurvivesARoundTrip()
    {
        using var fixture = new Fixture();
        ChatRepository repository = fixture.Module.Repository;

        Assert.Equal(string.Empty, repository.LoadSettings().DefaultChannelName);

        ChatSettings settings = repository.LoadSettings();
        settings.DefaultChannelName = "oncall";
        repository.SaveSettings(settings);

        Assert.Equal("oncall", repository.LoadSettings().DefaultChannelName);
    }

    [Fact]
    public void DefaultChannelName_SurvivesThroughTheWebSettingsSurface()
    {
        using var fixture = new Fixture();
        var surface = (IModuleSettingsJson)fixture.Module;

        JsonObject document = JsonNode.Parse(surface.GetSettingsJson())!.AsObject();
        document["defaultChannelName"] = "oncall";
        surface.ApplySettingsJson(document.ToJsonString());

        Assert.Equal("oncall", JsonNode.Parse(surface.GetSettingsJson())!["defaultChannelName"]!.GetValue<string>());
    }

    [Fact]
    public void AllowedRepliers_IsExposedOnTheWebSettingsSurface()
    {
        using var fixture = new Fixture();
        var surface = (IModuleSettingsJson)fixture.Module;
        ChatRepository repository = fixture.Module.Repository;

        repository.InsertChannel(NewChannel("oncall"));

        JsonNode? emitted = JsonNode.Parse(surface.GetSettingsJson())!["channels"]!.AsArray()[0]!["allowedRepliers"];
        Assert.Equal("Chad, chad.doe", emitted!.GetValue<string>());
    }

    // ── Schema migration ────────────────────────────────────────────────────

    [Fact]
    public void Initialize_AddsTheAllowedRepliersColumnToAnExistingDatabase()
    {
        // A database created before this column existed: CREATE TABLE IF NOT EXISTS will not
        // retro-fit it, so without the migration every read of the new column would fail.
        string directory = Path.Combine(Path.GetTempPath(), $"kaeo-chatmig-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var logging = new LoggingSettings { ApplicationDatabasePath = Path.Combine(directory, "app.db") };
        using var database = new AppDatabase(logging);
        IModuleDatabase raw = new ModuleDatabaseGateway(database);

        raw.ExecuteSchemaScript("""
            CREATE TABLE IF NOT EXISTS mcp_chat_channels (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL UNIQUE,
                provider_type TEXT NOT NULL,
                target TEXT NOT NULL DEFAULT '',
                credential_name TEXT NULL,
                webhook_url TEXT NULL,
                config_json TEXT NULL,
                enabled INTEGER NOT NULL DEFAULT 1,
                poll_interval_seconds INTEGER NOT NULL DEFAULT 15
            );
            CREATE TABLE IF NOT EXISTS mcp_chat_settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            INSERT INTO mcp_chat_channels (name, provider_type, target) VALUES ('legacy', 'slack', 'C9');
            """);

        var module = new ChatInterfaceModule();
        try
        {
            module.Initialize(new ModuleContext(
                raw,
                new FakeSecrets(),
                new HostInfo("localhost", 11434, apiExplorerEnabled: false, openApiSpecUrl: null),
                new NoopActivityLog(),
                directory));

            // The pre-existing row is still there and now carries an empty (admit-all) allowlist.
            ChatChannelConfig legacy = module.Repository.FindChannelByName("legacy")!;
            Assert.Equal(string.Empty, legacy.AllowedRepliers);

            legacy.AllowedRepliers = "Chad";
            module.Repository.UpdateChannel(legacy);
            Assert.True(module.Repository.FindChannelByName("legacy")!.IsAllowedReplier("chad"));
        }
        finally
        {
            TryDelete(directory);
        }
    }

    // ── Default channel resolution ──────────────────────────────────────────

    [Fact]
    public async Task OmittingTheChannel_WithSeveralChannels_AskForItByName()
    {
        using var fixture = new Fixture();
        fixture.Module.Repository.InsertChannel(NewChannel("oncall", admitAll: true));
        fixture.Module.Repository.InsertChannel(NewChannel("standup", admitAll: true));

        // Guessing between two channels would post somewhere the operator never intended.
        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Module.Bridge.ReadAsync("", 60, 20, CancellationToken.None));

        Assert.Contains("Provide a channel name", ex.Message);
    }

    [Fact]
    public async Task OmittingTheChannel_WithNoChannelsConfigured_AskForItByName()
    {
        using var fixture = new Fixture();

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Module.Bridge.ReadAsync("", 60, 20, CancellationToken.None));

        Assert.Contains("Provide a channel name", ex.Message);
    }

    [Fact]
    public async Task OmittingTheChannel_WithASingleChannel_UsesIt()
    {
        using var fixture = new Fixture();
        fixture.Module.Repository.InsertChannel(NewChannel("oncall", admitAll: true));

        // The help text promises that a lone channel needs no name, so a fresh single-channel
        // setup works without visiting Tools && Limits first.
        string result = await fixture.Module.Bridge.ReadAsync("", 60, 20, CancellationToken.None);

        Assert.Contains("'oncall'", result);
    }

    [Fact]
    public async Task OmittingTheChannel_WithOnlyADisabledChannel_AskForItByName()
    {
        using var fixture = new Fixture();
        fixture.Module.Repository.InsertChannel(NewChannel("oncall", admitAll: true, enabled: false));

        // A disabled channel is not a usable fallback; naming it makes the real problem obvious.
        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Module.Bridge.ReadAsync("", 60, 20, CancellationToken.None));

        Assert.Contains("Provide a channel name", ex.Message);
    }

    [Fact]
    public async Task OmittingTheChannel_UsesTheConfiguredDefault()
    {
        using var fixture = new Fixture();
        fixture.Module.Repository.InsertChannel(NewChannel("oncall", admitAll: true));
        ChatSettings settings = fixture.Module.Repository.LoadSettings();
        settings.DefaultChannelName = "oncall";
        fixture.Module.Repository.SaveSettings(settings);

        // The Discord provider cannot receive without a credential, so this returns the empty
        // buffer notice — but only after the default channel was resolved by name.
        string result = await fixture.Module.Bridge.ReadAsync("", 60, 20, CancellationToken.None);

        Assert.Contains("'oncall'", result);
    }

    [Fact]
    public async Task ADefaultThatNoLongerExists_IsReportedRatherThanIgnored()
    {
        using var fixture = new Fixture();
        ChatSettings settings = fixture.Module.Repository.LoadSettings();
        settings.DefaultChannelName = "deleted-channel";
        fixture.Module.Repository.SaveSettings(settings);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Module.Bridge.ReadAsync("", 60, 20, CancellationToken.None));

        Assert.Contains("deleted-channel", ex.Message);
        Assert.Contains("no longer configured", ex.Message);
    }

    [Fact]
    public async Task AnExplicitChannelName_StillWinsOverTheDefault()
    {
        using var fixture = new Fixture();
        fixture.Module.Repository.InsertChannel(NewChannel("oncall", admitAll: true));
        fixture.Module.Repository.InsertChannel(NewChannel("standup", admitAll: true));
        ChatSettings settings = fixture.Module.Repository.LoadSettings();
        settings.DefaultChannelName = "oncall";
        fixture.Module.Repository.SaveSettings(settings);

        string result = await fixture.Module.Bridge.ReadAsync("standup", 60, 20, CancellationToken.None);

        Assert.Contains("'standup'", result);
    }

    [Fact]
    public async Task ADefaultThatIsDisabled_ReportsTheChannelRatherThanTheDefault()
    {
        using var fixture = new Fixture();
        fixture.Module.Repository.InsertChannel(NewChannel("oncall", admitAll: true, enabled: false));
        ChatSettings settings = fixture.Module.Repository.LoadSettings();
        settings.DefaultChannelName = "oncall";
        fixture.Module.Repository.SaveSettings(settings);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Module.Bridge.ReadAsync("", 60, 20, CancellationToken.None));

        Assert.Contains("'oncall' is disabled", ex.Message);
    }

    // ── Fixtures ────────────────────────────────────────────────────────────

    private static ChatChannelConfig NewChannel(string name, bool admitAll = false, bool enabled = true) => new()
    {
        Name = name,
        ProviderType = "discord",
        Target = "1234567890",
        Enabled = enabled,
        AllowedRepliers = admitAll ? string.Empty : "Chad, chad.doe",
    };

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"kaeo-chatdef-{Guid.NewGuid():N}");

        public Fixture()
        {
            Directory.CreateDirectory(_directory);
            var logging = new LoggingSettings { ApplicationDatabasePath = Path.Combine(_directory, "app.db") };
            Database = new AppDatabase(logging);
            Context = new ModuleContext(
                new ModuleDatabaseGateway(Database),
                new FakeSecrets(),
                new HostInfo("localhost", 11434, apiExplorerEnabled: false, openApiSpecUrl: null),
                new NoopActivityLog(),
                _directory);
            Module = new ChatInterfaceModule();
            Module.Initialize(Context);
        }

        public AppDatabase Database { get; }

        public ModuleContext Context { get; }

        public ChatInterfaceModule Module { get; }

        public void Dispose()
        {
            Database.Dispose();
            TryDelete(_directory);
        }
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp artifacts.
        }
    }

    private sealed class FakeSecrets : ISecretProvider
    {
        public IReadOnlyList<string> ListCredentialNames() => [];
        public string? ResolveSecret(string credentialName) => null;
        public CredentialMaterial? ResolveCredential(string credentialName) => null;
    }

    private sealed class NoopActivityLog : IMcpActivityLog
    {
        public void Write(McpActivityEntry entry)
        {
        }
    }
}
