using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Module.ChatInterface;
using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// The Chat Interface test-send affordance: one message pushed at several channels at once through
/// the same path the AI's chat_send tool uses. What matters here is that a broken channel is
/// reported rather than fatal — the whole point of the feature is to learn which channels are down,
/// so one refusal must not hide the state of the rest, and must still land in the MCP activity log
/// the operator reads.
/// </summary>
public class ChatTestSendTests
{
    // ------------------------------------------------------------------ fan-out

    [Fact]
    public async Task TestSendAsync_BlankText_RefusesBeforeTouchingAnyChannel()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        module.Repository.ReplaceChannels([Channel("work")]);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => module.Bridge.TestSendAsync(["work"], "   ", null, CancellationToken.None));

        Assert.Contains("must not be empty", error.Message);
        Assert.Empty(fixture.Activity.Entries);
    }

    [Fact]
    public async Task TestSendAsync_ReportsEveryChannel_EvenAfterEarlierOnesFail()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        module.Repository.ReplaceChannels(
        [
            // Discord in webhook mode with no webhook URL is refused by the provider itself, so
            // this exercises a genuine send failure rather than only a lookup failure.
            Channel("broken", sendMode: "webhook"),
            Channel("off", enabled: false),
        ]);

        IReadOnlyList<ChatSendResult> results = await module.Bridge.TestSendAsync(
            ["broken", "off", "never-configured"], "ping", null, CancellationToken.None);

        Assert.Equal(new[] { "broken", "off", "never-configured" }, results.Select(r => r.Name));
        Assert.All(results, result => Assert.False(result.Success));

        Assert.Contains("webhook", results[0].Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("disabled", results[1].Detail);
        Assert.Contains("never-configured", results[2].Detail);
    }

    [Fact]
    public async Task TestSendAsync_ReportsEachLegOnceInOrder()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        module.Repository.ReplaceChannels([Channel("a"), Channel("b")]);

        CollectingProgress progress = new();
        IReadOnlyList<ChatSendResult> results = await module.Bridge.TestSendAsync(
            ["a", "b"], "ping", progress, CancellationToken.None);

        Assert.Equal(2, results.Count);
        Assert.Equal(results.Select(r => r.Name), progress.Seen.Select(r => r.Name));
        Assert.All(results, result => Assert.True(result.DurationMs >= 0));
    }

    [Fact]
    public async Task TestSendAsync_FailingLegIsWrittenToTheMcpActivityLog()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        module.Repository.ReplaceChannels([Channel("broken", sendMode: "webhook")]);

        await module.Bridge.TestSendAsync(["broken"], "ping", null, CancellationToken.None);

        // The operator's diagnosis lives in the MCP log, so a test send has to leave the same
        // trace there that a model's failing chat_send would.
        McpActivityEntry entry = Assert.Single(fixture.Activity.Entries);
        Assert.Equal("send", entry.Operation);
        Assert.Equal("broken", entry.Target);
        Assert.True(entry.IsError);
        Assert.False(string.IsNullOrWhiteSpace(entry.ErrorMessage));
    }

    [Fact]
    public async Task TestSendAsync_CancellationStopsTheBatchInsteadOfReportingAFailure()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        module.Repository.ReplaceChannels([Channel("a"), Channel("b")]);

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => module.Bridge.TestSendAsync(["a", "b"], "ping", null, cancellation.Token));
    }

    // ------------------------------------------------------------------ dashboard actions

    [Fact]
    public void RunAction_UnknownAction_IsReportedNotThrown()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);

        ModuleSettingsResult result = Actions(module).RunAction("not-an-action", null);

        Assert.False(result.Ok);
        Assert.Contains("not-an-action", result.Message);
    }

    [Fact]
    public void RunAction_TestChannelWithoutASelectedRecord_AsksWithoutSending()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        module.Repository.ReplaceChannels([Channel("work")]);

        ModuleSettingsResult result = Actions(module).RunAction("test-channel", null);

        Assert.False(result.Ok);
        Assert.Contains("which channel", result.Message);
        Assert.Empty(fixture.Activity.Entries);
    }

    [Fact]
    public void RunAction_ThreeArgumentForm_WithNothingTicked_AsksWithoutSending()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        module.Repository.ReplaceChannels([Channel("work")]);

        // The dashboard sends the typed text even when nothing is ticked; text is not a substitute
        // for a target, so this must still be a refusal rather than a send to an arbitrary channel.
        ModuleSettingsResult result = Actions(module).RunAction("test-channel", "hello", []);

        Assert.False(result.Ok);
        Assert.Contains("which channel", result.Message);
        Assert.Empty(fixture.Activity.Entries);
    }

    [Fact]
    public void RunAction_BlankTickedChannelName_IsRefusedWithoutSending()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        module.Repository.ReplaceChannels([Channel("work")]);

        ModuleSettingsResult result = Actions(module).RunAction("test-channel", "hello", [""]);

        Assert.False(result.Ok);
        Assert.DoesNotContain("Sent to", result.Message);
    }

    [Fact]
    public void RunAction_MultipleTickedChannels_TriesEveryOneOfThemInTickOrder()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        module.Repository.ReplaceChannels(
        [
            Channel("a", sendMode: "webhook"),
            Channel("b", sendMode: "webhook"),
        ]);

        ModuleSettingsResult result = Actions(module).RunAction("test-channel", "ping", ["b", "a"]);

        // The operator wants to know which of the ticked channels are down, so each one has to be
        // attempted and each one has to appear in the MCP log the dashboard points them at.
        Assert.False(result.Ok);
        Assert.Contains("All 2 channel(s) failed", result.Message);
        Assert.Contains("webhook", result.Message);
        Assert.Contains("a", result.Message);
        Assert.Contains("b", result.Message);
        Assert.Equal(new[] { "b", "a" }, fixture.Activity.Entries.Select(entry => entry.Target));
    }

    [Fact]
    public void RunAction_TestChannelOnAnUnknownChannel_ReportsTheReason()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        module.Repository.ReplaceChannels([Channel("work")]);

        ModuleSettingsResult result = Actions(module).RunAction("test-channel", "ghost");

        Assert.False(result.Ok);
        Assert.Contains("ghost", result.Message);
    }

    [Fact]
    public void RunAction_TestAllEnabled_WithNothingEnabled_SaysSoInsteadOfClaimingSuccess()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        module.Repository.ReplaceChannels([Channel("work", enabled: false)]);

        ModuleSettingsResult result = Actions(module).RunAction("test-all-enabled", null);

        Assert.False(result.Ok);
        Assert.Contains("enabled", result.Message);
    }

    [Fact]
    public void RunAction_TestAllEnabled_ReportsEveryFailingChannelItTried()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);
        module.Repository.ReplaceChannels(
        [
            Channel("broken", sendMode: "webhook"),
            Channel("off", enabled: false),
        ]);

        ModuleSettingsResult result = Actions(module).RunAction("test-all-enabled", null);

        // Only the enabled channel is attempted, but the operator must be told it failed.
        Assert.False(result.Ok);
        Assert.Contains("broken", result.Message);
        Assert.DoesNotContain("disabled", result.Message);
    }

    // ------------------------------------------------------------------ schema & message

    [Fact]
    public void Schema_DeclaresBothTestActionsAgainstTheChannelList()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);

        ModuleSettingsAction perChannel = Assert.Single(
            ((IModuleSettingsSchema)module).GetSettingsSchema().Actions,
            action => action.Id == "test-channel");
        ModuleSettingsAction all = Assert.Single(
            ((IModuleSettingsSchema)module).GetSettingsSchema().Actions,
            action => action.Id == "test-all-enabled");

        // A per-record action is keyed by the list's label path, which is the channel name.
        Assert.Equal("channels", perChannel.RecordListPath);
        Assert.Null(all.RecordListPath);
        Assert.NotNull(perChannel.Confirm);
        Assert.NotNull(all.Confirm);
    }

    [Fact]
    public void Schema_ThePerChannelActionIsATickListAndBothAskForTheMessageText()
    {
        using var fixture = new Fixture();
        ChatInterfaceModule module = Load(fixture);

        ModuleSettingsAction perChannel = Assert.Single(
            ((IModuleSettingsSchema)module).GetSettingsSchema().Actions,
            action => action.Id == "test-channel");
        ModuleSettingsAction all = Assert.Single(
            ((IModuleSettingsSchema)module).GetSettingsSchema().Actions,
            action => action.Id == "test-all-enabled");

        // The dashboard only draws a tick-list when told to, and only draws the text box when asked.
        Assert.True(perChannel.AllowMultipleRecords);
        Assert.False(all.AllowMultipleRecords);
        Assert.False(string.IsNullOrWhiteSpace(perChannel.Prompt));
        Assert.False(string.IsNullOrWhiteSpace(all.Prompt));
        // Pre-filling means a bare click still sends the recognisable probe message.
        Assert.StartsWith("[test]", perChannel.DefaultInput);
        Assert.StartsWith("[test]", all.DefaultInput);
    }

    [Fact]
    public void BuildTestMessage_IsMarkedAsATestAndNamesTheSendingMachine()
    {
        string message = ChatInterfaceModule.BuildTestMessage();

        Assert.StartsWith("[test]", message);
        Assert.Contains(Environment.MachineName, message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveTestMessage_BlankText_FallsBackToTheStandardProbe(string? text)
    {
        string message = ChatInterfaceModule.ResolveTestMessage(text);

        // Equality against BuildTestMessage() would race the clock, so check its shape instead.
        Assert.StartsWith("[test]", message);
        Assert.Contains(Environment.MachineName, message);
    }

    [Fact]
    public void ResolveTestMessage_TypedText_IsSentAsWrittenMinusSurroundingWhitespace()
    {
        Assert.Equal("ship it", ChatInterfaceModule.ResolveTestMessage("  ship it\n"));
    }

    [Fact]
    public void DescribeSuccess_NamesEveryChannelBecauseTheMessageIdDiffersPerChannel()
    {
        // Detail carries the message id, so quoting only the first leg would tell the operator the
        // send landed somewhere it did not. Every ticked channel has to appear, as it does in the
        // desktop panel.
        string message = ChatInterfaceModule.DescribeSuccess(
        [
            new ChatSendResult("ops", true, "1201", 410),
            new ChatSendResult("audit", true, "1202", 305),
        ]);

        Assert.Contains("all 2 channel(s)", message);
        Assert.Contains("ops", message);
        Assert.Contains("1201", message);
        Assert.Contains("audit", message);
        Assert.Contains("1202", message);
    }

    [Fact]
    public void DescribeSuccess_SingleChannel_ReadsAsOneSendNotABatch()
    {
        string message = ChatInterfaceModule.DescribeSuccess([new ChatSendResult("ops", true, "1201", 410)]);

        Assert.StartsWith("Sent to ops", message);
        Assert.DoesNotContain("channel(s)", message);
    }

    [Fact]
    public void DescribeSuccess_NothingWasSent_SaysSoRatherThanClaimingSuccess()
    {
        Assert.Equal("Nothing to send.", ChatInterfaceModule.DescribeSuccess([]));
    }

    // ------------------------------------------------------------------ helpers

    private static IModuleSettingsActions Actions(ChatInterfaceModule module) => module;

    private static ChatInterfaceModule Load(Fixture fixture)
    {
        var module = new ChatInterfaceModule();
        module.Initialize(fixture.Context);
        return module;
    }

    private static ChatChannelConfig Channel(string name, bool enabled = true, string? sendMode = null) => new()
    {
        Name = name,
        ProviderType = "discord",
        Target = "999",
        Enabled = enabled,
        // Webhook mode with no webhook URL is the cheapest way to make a real provider refuse:
        // it fails before any socket is opened, so the suite never reaches the network.
        ConfigJson = sendMode is null ? null : $$"""{"sendMode":"{{sendMode}}"}""",
    };

    /// <summary>
    /// Synchronous progress sink. <see cref="Progress{T}"/> would marshal through a scheduler and
    /// make the ordering assertions racy, which is not what these tests are about.
    /// </summary>
    private sealed class CollectingProgress : IProgress<ChatSendResult>
    {
        public List<ChatSendResult> Seen { get; } = [];

        public void Report(ChatSendResult value) => Seen.Add(value);
    }

    private sealed class FakeSecrets : ISecretProvider
    {
        public IReadOnlyList<string> ListCredentialNames() => [];
        public string? ResolveSecret(string credentialName) => null;
        public CredentialMaterial? ResolveCredential(string credentialName) => null;
    }

    private sealed class RecordingActivityLog : IMcpActivityLog
    {
        public List<McpActivityEntry> Entries { get; } = [];

        public void Write(McpActivityEntry entry) => Entries.Add(entry);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"kaeo-testsend-{Guid.NewGuid():N}");

        public Fixture()
        {
            Directory.CreateDirectory(_directory);
            var logging = new LoggingSettings
            {
                ApplicationDatabasePath = Path.Combine(_directory, "app.db"),
            };
            Database = new AppDatabase(logging);
            Activity = new RecordingActivityLog();
            Context = new ModuleContext(
                new ModuleDatabaseGateway(Database),
                new FakeSecrets(),
                new HostInfo("localhost", 11434, apiExplorerEnabled: false, openApiSpecUrl: null),
                Activity,
                _directory);
        }

        public AppDatabase Database { get; }

        public RecordingActivityLog Activity { get; }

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
}
