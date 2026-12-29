using System.Text.Json;
using System.Text.Json.Nodes;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Module.ChatInterface;
using Kaeo.LlmProxy.Module.CodeVector;
using Kaeo.LlmProxy.Module.Ssh;
using Kaeo.LlmProxy.Module.TeamCity;
using Kaeo.LlmProxy.Module.WebBrowsing;
using Kaeo.LlmProxy.Module.WebSearch;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Modules;

/// <summary>
/// Holds every module's web settings page to the same standard. The dashboard draws all four from
/// one renderer, so a schema that names a control the renderer does not have, points at a property
/// the module never returns, or omits a collection the module keeps in its own table would otherwise
/// only show up as a confusing page on somebody's server.
/// </summary>
public class ModuleSettingsSchemaConformanceTests
{
    /// <summary>The kinds <c>wwwroot/js/app.js</c>'s shared form renderer knows how to draw.</summary>
    private static readonly ModuleSettingsKind[] RenderableKinds =
    [
        ModuleSettingsKind.Bool, ModuleSettingsKind.Int, ModuleSettingsKind.Number,
        ModuleSettingsKind.Text, ModuleSettingsKind.Multiline, ModuleSettingsKind.Secret,
        ModuleSettingsKind.Enum, ModuleSettingsKind.Credential, ModuleSettingsKind.Model,
        ModuleSettingsKind.ListenAddress, ModuleSettingsKind.StringList,
        ModuleSettingsKind.Records, ModuleSettingsKind.Note,
    ];

    public static TheoryData<string, Func<IKaeoModule>> AllModules => new()
    {
        { "web search", () => new WebSearchModule() },
        { "ssh", () => new SshModule() },
        { "chat interface", () => new ChatInterfaceModule() },
        { "code vector store", () => new CodeVectorModule() },
        { "teamcity", () => new TeamCityModule() },
        { "web browsing", () => new WebBrowsingModule() },
    };

    /// <summary>
    /// The most common save of all: open the page, change nothing (or one unrelated value), press
    /// Save. The document the module itself produced must be acceptable to the module — a page that
    /// cannot save its own defaults is unusable, and the desktop never hits this because its dialogs
    /// only submit the fields they own.
    /// </summary>
    [Theory]
    [MemberData(nameof(AllModules))]
    public void UntouchedDocument_RoundTripsThroughTheModule(string name, Func<IKaeoModule> factory)
    {
        using var fixture = new Fixture();
        IKaeoModule module = Initialize(fixture, factory);
        IModuleSettingsJson surface = (IModuleSettingsJson)module;

        string before = surface.GetSettingsJson();
        surface.ApplySettingsJson(before);
        Assert.Equal(before, surface.GetSettingsJson());
    }

    [Theory]
    [MemberData(nameof(AllModules))]
    public void EverySchemaPath_ExistsInTheSettingsDocument(string name, Func<IKaeoModule> factory)
    {
        using var fixture = new Fixture();
        IKaeoModule module = Initialize(fixture, factory);
        ModuleSettingsSchema schema = Schema(module);
        JsonElement document = Json(module);

        foreach (ModuleSettingsGroup group in schema.Groups)
        {
            Assert.False(string.IsNullOrWhiteSpace(group.Title), $"{name}: a group has no title.");
            AssertCondition(document, group.VisibleWhen);
            foreach (ModuleSettingsField field in group.Fields)
                AssertField(name, field, document, group.Title);
        }
    }

    [Theory]
    [MemberData(nameof(AllModules))]
    public void EveryAction_TargetsSomethingTheSchemaDeclares(string name, Func<IKaeoModule> factory)
    {
        using var fixture = new Fixture();
        IKaeoModule module = Initialize(fixture, factory);
        ModuleSettingsSchema schema = Schema(module);

        HashSet<string> recordLists = schema.Groups
            .SelectMany(g => g.Fields)
            .Where(f => f.Kind == ModuleSettingsKind.Records)
            .Select(f => f.Path!)
            .ToHashSet(StringComparer.Ordinal);

        HashSet<string> actionIds = [];
        foreach (ModuleSettingsAction action in schema.Actions)
        {
            Assert.False(string.IsNullOrWhiteSpace(action.Id), $"{name}: an action has no id.");
            Assert.False(string.IsNullOrWhiteSpace(action.Label), $"{name}: action '{action.Id}' has no label.");
            Assert.True(actionIds.Add(action.Id), $"{name}: action id '{action.Id}' is declared twice.");
            Assert.True(module is IModuleSettingsActions,
                $"{name}: declares actions but does not implement {nameof(IModuleSettingsActions)}.");

            if (action.RecordListPath is not null)
                Assert.True(recordLists.Contains(action.RecordListPath),
                    $"{name}: action '{action.Id}' targets '{action.RecordListPath}', which is not a record list in the schema.");

            // Multi-select is a property of a record picker; with no list there is nothing to tick.
            Assert.True(!action.AllowMultipleRecords || action.RecordListPath is not null,
                $"{name}: action '{action.Id}' allows multiple records but is not bound to a record list.");
            // An inline action renders beside each row, so it needs the rows to sit beside.
            Assert.True(!action.InlineRecords || action.RecordListPath is not null,
                $"{name}: action '{action.Id}' is inline but is not bound to a record list.");
            Assert.True(action.DefaultInput is null || !string.IsNullOrWhiteSpace(action.Prompt),
                $"{name}: action '{action.Id}' pre-fills an input it never asks for.");
        }
    }

    /// <summary>
    /// The safety rule the whole design rests on: a settings document that does not mention a
    /// collection leaves that table alone. Were it read as "empty", one partial save would wipe a
    /// module's providers, connections, channels or repositories.
    /// </summary>
    [Fact]
    public void WebSearch_OmittingDomainRules_LeavesThePolicyAlone()
    {
        using var fixture = new Fixture();
        var module = new WebSearchModule();
        module.Initialize(fixture.Context);
        IModuleSettingsJson surface = module;

        surface.ApplySettingsJson(With(surface, doc =>
            doc["domainRules"] = new JsonArray(new JsonObject { ["ruleType"] = "deny", ["pattern"] = "internal.example" })));

        Assert.Equal(1, Rules(surface));

        surface.ApplySettingsJson(With(surface, doc => doc.Remove("domainRules")));
        Assert.Equal(1, Rules(surface));

        // An explicit empty list is still an instruction to clear the policy.
        surface.ApplySettingsJson(With(surface, doc => doc["domainRules"] = new JsonArray()));
        Assert.Equal(0, Rules(surface));
    }

    [Fact]
    public void Ssh_OmittingConnections_LeavesThemAlone()
    {
        using var fixture = new Fixture();
        var module = new SshModule();
        module.Initialize(fixture.Context);
        IModuleSettingsJson surface = module;

        surface.ApplySettingsJson(With(surface, doc =>
            doc["connections"] = new JsonArray(new JsonObject
            {
                ["name"] = "build", ["host"] = "build.local", ["port"] = 22,
                ["username"] = "ci", ["idleTimeoutSeconds"] = 0,
            })));
        Assert.Equal(1, Count(surface, "connections"));

        surface.ApplySettingsJson(With(surface, doc => doc.Remove("connections")));
        Assert.Equal(1, Count(surface, "connections"));
    }

    [Fact]
    public void Chat_OmittingChannels_LeavesThemAlone()
    {
        using var fixture = new Fixture();
        var module = new ChatInterfaceModule();
        module.Initialize(fixture.Context);
        IModuleSettingsJson surface = module;

        surface.ApplySettingsJson(With(surface, doc =>
            doc["channels"] = new JsonArray(new JsonObject
            {
                ["name"] = "oncall", ["providerType"] = "slack", ["target"] = "C123",
                ["enabled"] = true, ["pollIntervalSeconds"] = 15,
            })));
        Assert.Equal(1, Count(surface, "channels"));

        surface.ApplySettingsJson(With(surface, doc => doc.Remove("channels")));
        Assert.Equal(1, Count(surface, "channels"));
    }

    [Fact]
    public void CodeVector_OmittingRepositories_LeavesThemAlone()
    {
        using var fixture = new Fixture();
        var module = new CodeVectorModule();
        module.Initialize(fixture.Context);
        IModuleSettingsJson surface = module;

        surface.ApplySettingsJson(With(surface, doc =>
            doc["repositories"] = new JsonArray(new JsonObject
            {
                ["collectionName"] = "amethyst", ["remoteUrl"] = "https://git.example/amethyst.git",
                ["branch"] = "main",
            })));
        Assert.Equal(1, Count(surface, "repositories"));

        surface.ApplySettingsJson(With(surface, doc => doc.Remove("repositories")));
        Assert.Equal(1, Count(surface, "repositories"));
    }

    /// <summary>
    /// A record list must survive a save that does not mention every property of a record: the
    /// dashboard only edits what its schema describes, and anything else the module stores has to
    /// come back unchanged.
    /// </summary>
    [Fact]
    public void Chat_ChannelSave_KeepsProviderSettingsItDidNotEdit()
    {
        using var fixture = new Fixture();
        var module = new ChatInterfaceModule();
        module.Initialize(fixture.Context);
        IModuleSettingsJson surface = module;

        surface.ApplySettingsJson(With(surface, doc =>
            doc["channels"] = new JsonArray(new JsonObject
            {
                ["name"] = "standup", ["providerType"] = "teams", ["target"] = "",
                ["webhookUrl"] = "https://outlook.office.com/webhook/abc",
                ["tenantId"] = "tenant-1", ["clientId"] = "client-1", ["chatId"] = "chat-1",
                ["enabled"] = true, ["pollIntervalSeconds"] = 30,
            })));

        JsonElement channel = JsonDocument.Parse(surface.GetSettingsJson()).RootElement
            .GetProperty("channels")[0];
        Assert.Equal("tenant-1", channel.GetProperty("tenantId").GetString());
        // The webhook URL embeds a token, so it is never sent back to the browser.
        Assert.False(channel.TryGetProperty("webhookUrl", out _));
        Assert.True(channel.GetProperty("hasWebhookUrl").GetBoolean());

        // Editing an unrelated value must not lose the Teams configuration or the stored webhook.
        surface.ApplySettingsJson(With(surface, doc =>
        {
            JsonObject kept = doc["channels"]![0]!.AsObject();
            doc["channels"] = new JsonArray(new JsonObject
            {
                ["name"] = kept["name"]!.DeepClone(),
                ["providerType"] = kept["providerType"]!.DeepClone(),
                ["target"] = "",
                ["tenantId"] = kept["tenantId"]!.DeepClone(),
                ["clientId"] = kept["clientId"]!.DeepClone(),
                ["chatId"] = kept["chatId"]!.DeepClone(),
                ["enabled"] = false,
                ["pollIntervalSeconds"] = 45,
            });
        }));

        JsonElement after = JsonDocument.Parse(surface.GetSettingsJson()).RootElement.GetProperty("channels")[0];
        Assert.Equal("tenant-1", after.GetProperty("tenantId").GetString());
        Assert.Equal("chat-1", after.GetProperty("chatId").GetString());
        Assert.True(after.GetProperty("hasWebhookUrl").GetBoolean());
        Assert.False(after.GetProperty("enabled").GetBoolean());
        Assert.Equal(45, after.GetProperty("pollIntervalSeconds").GetInt32());
    }

    [Fact]
    public void Chat_RejectsAProviderItDoesNotImplement()
    {
        using var fixture = new Fixture();
        var module = new ChatInterfaceModule();
        module.Initialize(fixture.Context);
        IModuleSettingsJson surface = module;

        ArgumentException ex = Assert.Throws<ArgumentException>(() => surface.ApplySettingsJson(With(surface, doc =>
            doc["channels"] = new JsonArray(new JsonObject
            {
                ["name"] = "nope", ["providerType"] = "irc", ["target"] = "#chan",
            }))));
        Assert.True(ex.Message.Contains("provider", StringComparison.OrdinalIgnoreCase), ex.Message);
    }

    [Fact]
    public void WebSearch_RejectsAProviderOutsideTheCatalog()
    {
        using var fixture = new Fixture();
        var module = new WebSearchModule();
        module.Initialize(fixture.Context);
        IModuleSettingsJson surface = module;

        ArgumentException ex = Assert.Throws<ArgumentException>(() => surface.ApplySettingsJson(With(surface, doc =>
            doc["providers"] = new JsonArray(new JsonObject
            {
                ["name"] = "Google", ["isEnabled"] = true, ["endpoint"] = "https://google.com",
            }))));
        Assert.True(ex.Message.Contains("Unknown search provider", StringComparison.Ordinal), ex.Message);
    }

    [Fact]
    public void WebSearch_KeepsTheProviderCatalogWhenItIsNotMentioned()
    {
        using var fixture = new Fixture();
        var module = new WebSearchModule();
        module.Initialize(fixture.Context);
        IModuleSettingsJson surface = module;

        int before = Count(surface, "providers");
        Assert.True(before > 0, "the catalog should be seeded on initialize");

        surface.ApplySettingsJson(With(surface, doc => doc.Remove("providers")));
        Assert.Equal(before, Count(surface, "providers"));
    }

    // ------------------------------------------------------------------ assertions

    private static void AssertField(string module, ModuleSettingsField field, JsonElement document, string group)
    {
        string where = $"{module}/{group}/{field.Label}";

        Assert.True(RenderableKinds.Contains(field.Kind), $"{where}: the dashboard has no renderer for {field.Kind}.");
        Assert.False(string.IsNullOrWhiteSpace(field.Label), $"{where}: a field has no label.");

        if (field.Kind == ModuleSettingsKind.Note)
        {
            Assert.Null(field.Path);
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(field.Path), $"{where}: a value field has no path.");
            Assert.True(TryResolve(document, field.Path!), $"{where}: path '{field.Path}' is not in the settings document.");
        }

        if (field.Kind == ModuleSettingsKind.Enum)
        {
            Assert.NotEmpty(field.Options ?? []);
            Assert.DoesNotContain(field.Options!, o => string.IsNullOrWhiteSpace(o.Value));
        }

        if (field.Kind == ModuleSettingsKind.Records)
        {
            Assert.NotEmpty(field.ItemFields ?? []);
            Assert.False(string.IsNullOrWhiteSpace(field.ItemLabelPath),
                $"{where}: a record list needs a field to label its rows by.");

            // Item paths are relative to one element; check them against a row when the module has one.
            JsonElement rows = Resolve(document, field.Path!);
            Assert.Equal(JsonValueKind.Array, rows.ValueKind);
            HashSet<string> itemPaths = field.ItemFields!
                .Where(i => !string.IsNullOrWhiteSpace(i.Path))
                .Select(i => i.Path!)
                .ToHashSet(StringComparer.Ordinal);
            if (rows.GetArrayLength() > 0)
            {
                JsonElement row = rows[0];
                foreach (ModuleSettingsField item in field.ItemFields!)
                {
                    Assert.True(TryResolve(row, item.Path!),
                        $"{where}: item path '{item.Path}' is not in a stored record.");
                    // Several providers share one row, so a row's fields hide and show each other. A
                    // rule that reads something the row never carries can never be satisfied, which
                    // silently hides the field forever.
                    AssertRowCondition($"{where}/{item.Label}", item.VisibleWhen, row, itemPaths);
                }
            }
        }

        AssertCondition(document, field.VisibleWhen);
    }

    /// <summary>
    /// Checks a row-scoped visibility rule. A clause may read a value the stored row already has or
    /// one the renderer supplies when the row is new; both are legitimate, anything else is a typo.
    /// </summary>
    private static void AssertRowCondition(string where, ModuleSettingsCondition? condition,
        JsonElement row, HashSet<string> itemPaths)
    {
        foreach (ModuleSettingsCondition clause in Clauses(condition))
        {
            Assert.True(TryResolve(row, clause.Path) || itemPaths.Contains(clause.Path),
                $"{where}: a visibility rule reads '{clause.Path}', which is neither in a stored record nor a field of the row.");
        }
    }

    /// <summary>Flattens a condition and everything it is conjoined with into the clauses it tests.</summary>
    private static IEnumerable<ModuleSettingsCondition> Clauses(ModuleSettingsCondition? condition)
    {
        if (condition is null) yield break;
        yield return condition;
        foreach (ModuleSettingsCondition nested in condition.All ?? [])
            foreach (ModuleSettingsCondition clause in Clauses(nested))
                yield return clause;
    }

    private static void AssertCondition(JsonElement document, ModuleSettingsCondition? condition)
    {
        foreach (ModuleSettingsCondition clause in Clauses(condition))
        {
            Assert.True(TryResolve(document, clause.Path),
                $"a visibility rule reads '{clause.Path}', which is not in the settings document.");
        }
    }

    // ------------------------------------------------------------------ helpers

    private static IKaeoModule Initialize(Fixture fixture, Func<IKaeoModule> factory)
    {
        IKaeoModule module = factory();
        module.Initialize(fixture.Context);
        return module;
    }

    private static ModuleSettingsSchema Schema(IKaeoModule module) =>
        Assert.IsAssignableFrom<IModuleSettingsSchema>(module).GetSettingsSchema();

    private static JsonElement Json(IKaeoModule module) =>
        JsonDocument.Parse(((IModuleSettingsJson)module).GetSettingsJson()).RootElement.Clone();

    private static string With(IModuleSettingsJson surface, Action<JsonObject> edit)
    {
        JsonObject doc = JsonNode.Parse(surface.GetSettingsJson())!.AsObject();
        edit(doc);
        return doc.ToJsonString();
    }

    private static int Count(IModuleSettingsJson surface, string property)
    {
        using JsonDocument doc = JsonDocument.Parse(surface.GetSettingsJson());
        return doc.RootElement.GetProperty(property).GetArrayLength();
    }

    private static int Rules(IModuleSettingsJson surface) => Count(surface, "domainRules");

    private static bool TryResolve(JsonElement root, string path)
    {
        JsonElement current = root;
        foreach (string part in path.Split('.'))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out JsonElement next))
                return false;
            current = next;
        }
        return true;
    }

    private static JsonElement Resolve(JsonElement root, string path)
    {
        JsonElement current = root;
        foreach (string part in path.Split('.'))
            current = current.GetProperty(part);
        return current;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"kaeo-modschema-{Guid.NewGuid():N}");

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
