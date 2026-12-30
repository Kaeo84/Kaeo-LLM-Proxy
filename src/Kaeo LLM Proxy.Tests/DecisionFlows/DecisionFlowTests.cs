using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Services.DecisionFlows;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Kaeo.LlmProxy.Tests.DecisionFlows;

/// <summary>
/// Covers the decision-flow surface: the step-graph model, its persistence in
/// <c>model_mappings.flow_json</c>, and the code_search reply parser the runner feeds to Gate 1.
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
        ModelMapping mapping = new()
        {
            ProxyName = "flow-code",
            ModelName = "flow-code",
            UpstreamUrl = "http://localhost:8080",
            Flow = FlowDefinition.Canonical(fastModelId: 1, strongModelId: 2),
        };
        mapping.EnsureId();

        using (AppDatabase setup = OpenDatabase(path))
            setup.SaveModelMappings([mapping]);

        using AppDatabase database = OpenDatabase(path);
        ModelMapping reloaded = Assert.Single(database.LoadModelMappings());

        Assert.True(reloaded.IsFlow);
        Assert.NotNull(reloaded.Flow);
        Assert.Equal(1, reloaded.Flow!.FastModelId);
        Assert.Equal(2, reloaded.Flow.StrongModelId);
        Assert.Equal(5, reloaded.Flow.Steps.Count);
        FlowStep verify = reloaded.Flow.Steps[^1];
        Assert.Equal(FlowStepKind.Verify, verify.Kind);
        Assert.Equal(1, verify.MaxRetries);
        Assert.Equal(FlowStepFailAction.Retry, verify.OnFail);
        Assert.Equal(0.45, reloaded.Flow.Steps[1].Threshold);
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
        Assert.False(Assert.Single(database.LoadModelMappings()).IsFlow);
    }

    [Fact]
    public void MalformedFlowJsonDoesNotStopMappingLoad()
    {
        string path = NewDatabasePath();
        using (AppDatabase setup = OpenDatabase(path))
        {
            setup.SaveModelMappings([new ModelMapping { ProxyName = "good", ModelName = "good", UpstreamUrl = "http://x" }]);
            using SqliteConnection connection = new($"Data Source={path}");
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "UPDATE model_mappings SET flow_json = '{not json' WHERE proxy_name = 'good';";
            command.ExecuteNonQuery();
        }

        using AppDatabase database = OpenDatabase(path);
        ModelMapping loaded = Assert.Single(database.LoadModelMappings());
        Assert.False(loaded.IsFlow);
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
}