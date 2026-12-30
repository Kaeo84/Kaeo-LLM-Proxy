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
}