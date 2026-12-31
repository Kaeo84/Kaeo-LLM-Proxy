using System.Text.Json.Nodes;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Services.DecisionFlows;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Kaeo.LlmProxy.Tests.DecisionFlows;

/// <summary>
/// Covers the decision-flow surface: the step-graph model, its persistence in the named
/// <c>flows</c> table (with mappings referencing one by <c>flow_id</c>), and the code_search
/// reply parser the runner feeds to Gate 1.
/// </summary>
public class DecisionFlowTests
{
    private static string NewDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"kaeo-flow-{Guid.NewGuid():N}.db");

    private static AppDatabase OpenDatabase(string path) =>
        new(new LoggingSettings { ApplicationDatabasePath = path });

    [Fact]
    public void FlowDefinitionSurvivesSaveAndReload()
    {
        string path = NewDatabasePath();
        FlowRecord flow = new()
        {
            Id = 1,
            Name = "canonical",
            Definition = FlowDefinition.Canonical(fastModelId: 1, strongModelId: 2),
        };
        ModelMapping mapping = new()
        {
            ProxyName = "flow-code",
            ModelName = "flow-code",
            UpstreamUrl = "http://localhost:8080",
            FlowId = flow.Id,
        };
        mapping.EnsureId();

        using (AppDatabase setup = OpenDatabase(path))
        {
            setup.SaveFlows([flow]);
            setup.SaveModelMappings([mapping]);
        }

        using AppDatabase database = OpenDatabase(path);
        FlowRecord reloaded = Assert.Single(database.LoadFlows());
        ModelMapping linked = Assert.Single(database.LoadModelMappings());

        Assert.Equal(1, reloaded.Id);
        Assert.Equal("canonical", reloaded.Name);
        Assert.Equal(1, reloaded.Definition.FastModelId);
        Assert.Equal(2, reloaded.Definition.StrongModelId);
        Assert.Equal(5, reloaded.Definition.Steps.Count);
        FlowStep verify = reloaded.Definition.Steps[^1];
        Assert.Equal(FlowStepKind.Verify, verify.Kind);
        Assert.Equal(1, verify.MaxRetries);
        Assert.Equal(FlowStepFailAction.Retry, verify.OnFail);
        Assert.Equal(0.45, reloaded.Definition.Steps[1].Threshold);
        Assert.Equal(flow.Id, linked.FlowId);
    }

    [Fact]
    public void PlainMappingCarriesNoFlow()
    {
        string path = NewDatabasePath();
        ModelMapping mapping = new() { ProxyName = "plain", ModelName = "plain", UpstreamUrl = "http://x" };
        mapping.EnsureId();

        using (AppDatabase setup = OpenDatabase(path))
            setup.SaveModelMappings([mapping]);

        using AppDatabase database = OpenDatabase(path);
        Assert.Null(Assert.Single(database.LoadModelMappings()).FlowId);
    }

    [Fact]
    public void MalformedFlowJsonDoesNotStopFlowLoad()
    {
        string path = NewDatabasePath();
        using (AppDatabase setup = OpenDatabase(path))
        {
            setup.SaveFlows([new FlowRecord { Id = 1, Name = "good", Definition = FlowDefinition.Canonical(1, 2) }]);
            using SqliteConnection connection = new($"Data Source={path}");
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "UPDATE flows SET definition_json = '{not json' WHERE name = 'good';";
            command.ExecuteNonQuery();
        }

        using AppDatabase database = OpenDatabase(path);
        FlowRecord loaded = Assert.Single(database.LoadFlows());
        Assert.Empty(loaded.Definition.Steps);
    }

    [Fact]
    public void DuplicateGivesFreshStepIdsAndSameShape()
    {
        FlowDefinition flow = FlowDefinition.Canonical(1, 2);
        FlowDefinition copy = flow.Duplicate();

        Assert.Equal(flow.FastModelId, copy.FastModelId);
        Assert.Equal(flow.Steps.Count, copy.Steps.Count);
        Assert.DoesNotContain(copy.Steps[0].Id, flow.Steps.Select(s => s.Id));
        Assert.Equal(flow.Steps[0].Kind, copy.Steps[0].Kind);
    }

    [Fact]
    public void ParseCodeSearchExtractsTitleScoreAndBody()
    {
        string reply = string.Join('\n',
            "Found 1 result(s):",
            "",
            "📄 src/Foo.cs (lines 10-20)",
            "   Similarity: 87.5%",
            "   int Bar() {",
            "       return 1;",
            "   }",
            "");

        List<DecisionFlowRunner.Chunk> chunks = DecisionFlowRunner.ParseCodeSearch(reply);

        DecisionFlowRunner.Chunk chunk = Assert.Single(chunks);
        Assert.Equal("src/Foo.cs (lines 10-20)", chunk.Title);
        Assert.Equal(0.875, chunk.Score, 3);
        Assert.Contains("int Bar()", chunk.Content);
    }

    [Fact]
    public void PresetPromptsAreDistinctAndUnknownPresetIsEmpty()
    {
        Assert.NotEqual(DecisionFlowRunner.PresetPrompt("route"), DecisionFlowRunner.PresetPrompt("verify"));
        Assert.Equal(string.Empty, DecisionFlowRunner.PresetPrompt("nonsense"));
    }

    // ── Fail-closed routing: a Decide step must never silently guess a model ──

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private static DecisionFlowRunner RunnerWith(AppSettings settings, Func<HttpRequestMessage, HttpResponseMessage>? responder = null) =>
        new(settings,
            responder is null ? new HttpClient() : new HttpClient(new StubHandler(responder)),
            (_, _, _) => Task.FromResult(new List<DecisionFlowRunner.Chunk>()));

    private static AppSettings FlowSettings(params ModelMapping[] mappings)
    {
        AppSettings settings = new();
        settings.ModelMappings.AddRange(mappings);
        return settings;
    }

    private static ModelMapping Mapping(int id, string name) => new()
    {
        Id = id,
        ProxyName = name,
        ModelName = name,
        UpstreamUrl = "http://127.0.0.1:9",
    };

    private static DecisionFlowRunner.FlowRequest Request(FlowDefinition flow) => new()
    {
        Flow = flow,
        Messages = [new JsonObject { ["role"] = "user", ["content"] = "refactor the parser" }],
    };

    private static FlowDefinition FlowWith(params FlowStep[] steps) => new()
    {
        FastModelId = 1,
        StrongModelId = 2,
        Steps = [.. steps],
    };

    [Fact]
    public async Task DecideWithoutDecisionModelErrorsTheRequest()
    {
        AppSettings settings = FlowSettings(Mapping(1, "fast"), Mapping(2, "strong"));
        DecisionFlowRunner runner = RunnerWith(settings);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runner.RunAsync(Request(FlowWith(new FlowStep { Kind = FlowStepKind.Decide })), CancellationToken.None));

        Assert.Contains("no decision model", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DecideWithFailingVerdictCallErrorsTheRequest()
    {
        AppSettings settings = FlowSettings(Mapping(1, "fast"), Mapping(2, "strong"));
        settings.DecisionModelId = 2;
        DecisionFlowRunner runner = RunnerWith(settings, _ => new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway));

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runner.RunAsync(Request(FlowWith(new FlowStep { Kind = FlowStepKind.Decide })), CancellationToken.None));

        Assert.Contains("verdict call failed", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DecideWithUnrecognizedVerdictTokenErrorsTheRequest()
    {
        AppSettings settings = FlowSettings(Mapping(1, "fast"), Mapping(2, "strong"));
        settings.DecisionModelId = 2;
        DecisionFlowRunner runner = RunnerWith(settings, _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{"content":"MAYBE"}}]}"""),
        });

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runner.RunAsync(Request(FlowWith(new FlowStep { Kind = FlowStepKind.Decide })), CancellationToken.None));

        Assert.Contains("unrecognized verdict", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SwitchRoutesToChosenChoiceModel()
    {
        AppSettings settings = FlowSettings(Mapping(1, "fast"), Mapping(2, "strong"));
        settings.DecisionModelId = 2;
        DecisionFlowRunner runner = RunnerWith(settings, _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{"content":"ROUTE_STRONG"}}]}"""),
        });
        FlowStep switchStep = new()
        {
            Kind = FlowStepKind.Switch,
            Choices =
            [
                new FlowSwitchChoice { Label = "ROUTE_STRONG", ModelId = 2 },
                new FlowSwitchChoice { Label = "ROUTE_FAST", ModelId = 1 },
            ],
        };

        DecisionFlowRunner.FlowResult result = await runner.RunAsync(
            Request(FlowWith(switchStep, new FlowStep { Kind = FlowStepKind.Generate })), CancellationToken.None);

        Assert.Contains("switch=ROUTE_STRONG", result.Trace, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveOrderFollowsNextChainAndAppendsOrphans()
    {
        FlowStep a = new() { Id = "a", Kind = FlowStepKind.CodeSearch, Next = "c" };
        FlowStep b = new() { Id = "b", Kind = FlowStepKind.Rerank };
        FlowStep c = new() { Id = "c", Kind = FlowStepKind.Decide };

        List<FlowStep> order = DecisionFlowRunner.ResolveOrder([a, b, c]);

        Assert.Equal(["a", "c", "b"], order.Select(s => s.Id).ToList());
    }

    [Fact]
    public async Task StrongRouteWithoutStrongModelErrorsTheRequest()
    {
        AppSettings settings = FlowSettings(Mapping(1, "fast"), Mapping(2, "strong"));
        settings.DecisionModelId = 2;
        settings.ModelMappings.RemoveAll(m => m.Id == 2 && m.ProxyName == "strong");
        DecisionFlowRunner runner = RunnerWith(settings, _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{"content":"ROUTE_STRONG"}}]}"""),
        });
        // Re-add the decision mapping under a different id so the verdict call still resolves.
        settings.ModelMappings.Add(Mapping(3, "decider"));
        settings.DecisionModelId = 3;

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runner.RunAsync(Request(FlowWith(
                new FlowStep { Kind = FlowStepKind.Decide },
                new FlowStep { Kind = FlowStepKind.Generate })), CancellationToken.None));

        Assert.Contains("no strong model", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}